using OpenTap;

namespace InstrumentComponents.OpenTap.Tests;

public class TapPlanRoundTripTests
{
    [Fact]
    public void AllEightInstrumentsRoundTripWithoutBroker()
    {
        foreach (var type in OpenTapCatalog.InstrumentTypes())
        {
            var original = (DeviceInstrument)OpenTapCatalog.Create(type);
            original.Name = $"Bench {type.Name}";
            original.VisaAddress = "TCPIP0::192.0.2.10::inst0::INSTR";
            original.IoTimeoutMilliseconds = 2500;

            var serializer = new TapSerializer();
            var xml = serializer.SerializeToString(original);
            Assert.Contains(type.Name, xml, StringComparison.Ordinal);
            Assert.Contains(original.VisaAddress, xml, StringComparison.Ordinal);
            Assert.DoesNotContain("Ivi.Visa", xml, StringComparison.Ordinal);

            var loaded = serializer.DeserializeFromString(xml, TypeData.FromType(type));
            Assert.IsType(type, loaded);
            var instrument = Assert.IsAssignableFrom<DeviceInstrument>(loaded);
            Assert.Equal(original.VisaAddress, instrument.VisaAddress);
            Assert.Equal(2500, instrument.IoTimeoutMilliseconds);

            var ex = Assert.Throws<InvalidOperationException>(() => instrument.Open());
            Assert.Contains("Attach a device or register", ex.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TestPlanRoundTripsEveryStepBoundToTypedInstruments()
    {
        InstrumentSettingsScope.Run(() =>
        {
            var instruments = CreateNamedInstruments();
            foreach (var instrument in instruments.Values)
                InstrumentSettings.Current.Add(instrument);

            var plan = new TestPlan();
            foreach (var type in OpenTapCatalog.StepTypes())
                plan.ChildTestSteps.Add(CreateBoundStep(type, instruments));

            var directory = Path.Combine(Path.GetTempPath(), $"ic-opentap-{Guid.NewGuid():N}");
            Directory.CreateDirectory(directory);
            try
            {
                var planPath = Path.Combine(directory, "AllSteps.TapPlan");
                var settingsPath = Path.Combine(directory, "Instruments.xml");
                plan.Save(planPath);
                File.WriteAllText(settingsPath, new TapSerializer().SerializeToString(InstrumentSettings.Current));

                var xml = File.ReadAllText(planPath);
                foreach (var type in OpenTapCatalog.StepTypes())
                    Assert.Contains(type.FullName!, xml, StringComparison.Ordinal);
                foreach (var type in instruments.Values.Where(i=>loadedInstrumentsInPlan(plan).Contains(i)).Select(i=>i.GetType()))
                    Assert.Contains($"emb:{type.FullName!}", xml, StringComparison.Ordinal);

                InstrumentSettings.Current.Clear();
                using (var stream = File.OpenRead(settingsPath))
                    ComponentSettings.SetCurrent(stream);

                var loaded = TestPlan.Load(planPath);
                Assert.Equal(OpenTapCatalog.StepTypes().Count, loaded.ChildTestSteps.Count);
                foreach (var (expectedType, loadedStep) in OpenTapCatalog.StepTypes().Zip(loaded.ChildTestSteps))
                {
                    Assert.Equal(expectedType, loadedStep.GetType());
                    var instrument = InstrumentOf(loadedStep);
                    Assert.NotNull(instrument);
                    Assert.False(string.IsNullOrWhiteSpace(instrument.VisaAddress));
                    var ex = Assert.Throws<InvalidOperationException>(() => instrument.Open());
                    Assert.Contains("Attach a device or register", ex.Message, StringComparison.Ordinal);
                }
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        });
    }

    [Fact]
    public void BaselineSerializedLegacyPlanLoadsAndExecutesUnmodified()
    {
        InstrumentSettingsScope.Run(() => {
            var fixture=RepoPaths.Golden("Legacy.TapPlan");
            using(var settings=File.OpenRead(RepoPaths.Golden("Legacy.Instruments.xml")))ComponentSettings.SetCurrent(settings);
            var plan=TestPlan.Load(fixture);
            var source=Assert.IsType<FgenConfigureOutputStep>(plan.ChildTestSteps[0]);Assert.True(source.OutputEnabled);
            var scalar=Assert.IsType<DmmMeasureScalarStep>(plan.ChildTestSteps[1]);var samples=Assert.IsType<DmmMeasureVoltageDcStep>(plan.ChildTestSteps[2]);
            Assert.Same(scalar.Instrument,samples.Instrument);
            var generator=new OpaqueDevice();var dmm=new OpaqueDevice();source.Instrument.AttachDevice(generator.OpenHandle(),true);scalar.Instrument.AttachDevice(dmm.OpenHandle(),true);
            var tables=new ExtendedOperationOracleTests.Tables();Assert.Equal(Verdict.Pass,plan.Execute([tables]).Verdict);
            Assert.Equal(1,generator.Closes);Assert.Equal(1,dmm.Closes);
            Assert.Contains(generator.Calls,c=>c is InstrumentComponents.Drivers.Catalog.FunctionGeneratorOutputEnableRequest output&&output.Enabled);
            Assert.Contains(tables.Values,t=>t.Name==PhaseIResults.ScalarTable&&t.Columns.Select(c=>c.Name).SequenceEqual(PhaseIResults.ScalarColumns));
            Assert.Contains(tables.Values,t=>t.Name==PhaseIResults.SampleTable&&t.Columns.Select(c=>c.Name).SequenceEqual(PhaseIResults.SampleColumns));
        });
    }

    private static HashSet<DeviceInstrument> loadedInstrumentsInPlan(TestPlan plan) => plan.ChildTestSteps.Select(InstrumentOf).ToHashSet();

    private static Dictionary<Type, DeviceInstrument> CreateNamedInstruments()
    {
        var instruments = new Dictionary<Type, DeviceInstrument>();
        foreach (var type in OpenTapCatalog.InstrumentTypes())
        {
            var instrument = (DeviceInstrument)OpenTapCatalog.Create(type);
            instrument.Name = type.Name;
            instrument.VisaAddress = $"TCPIP0::{type.Name}::inst0::INSTR";
            instrument.IoTimeoutMilliseconds = 1234;
            instruments[type] = instrument;
        }

        return instruments;
    }

    private static TestStep CreateBoundStep(Type stepType, IReadOnlyDictionary<Type, DeviceInstrument> instruments)
    {
        var step = (TestStep)OpenTapCatalog.Create(stepType);
        var property = stepType.GetProperty("Instrument")
            ?? throw new InvalidOperationException($"{stepType.Name} has no Instrument property.");
        property.SetValue(step, ResolveInstrument(property.PropertyType, instruments));
        return step;
    }

    private static DeviceInstrument ResolveInstrument(Type instrumentType, IReadOnlyDictionary<Type, DeviceInstrument> instruments)
    {
        if (instrumentType == typeof(DeviceInstrument))
            return instruments[typeof(GenericDeviceInstrument)];
        if (instruments.TryGetValue(instrumentType, out var instrument))
            return instrument;
        throw new InvalidOperationException($"no instrument registered for {instrumentType.FullName}");
    }

    private static DeviceInstrument InstrumentOf(ITestStep step)
    {
        var property = step.GetType().GetProperty("Instrument")
            ?? throw new InvalidOperationException($"{step.GetType().Name} has no Instrument property.");
        return Assert.IsAssignableFrom<DeviceInstrument>(property.GetValue(step));
    }
}
