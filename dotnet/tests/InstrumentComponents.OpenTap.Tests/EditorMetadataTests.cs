using System.ComponentModel;
using InstrumentComponents.Drivers.Catalog;
using OpenTap;

namespace InstrumentComponents.OpenTap.Tests;
public sealed class EditorMetadataTests
{
    [Fact]
    public void RealOpenTapAnnotationsExposeEnumsUnitsRulesAndReadOnlyPreview()
    {
        var step=new CounterConfigureInputStep();var type=TypeData.GetTypeData(step);
        var slope=type.GetMember(nameof(step.Slope));
        var annotations=AnnotationCollection.Annotate(step).AnnotateMember(slope,step);annotations.Read();
        var choices=annotations.Get<IAvailableValuesAnnotation>();Assert.NotNull(choices);
        Assert.Equal(Enum.GetValues<EdgeSlope>(),choices.AvailableValues.Cast<EdgeSlope>());
        var volts=type.GetMember(nameof(step.LevelVolts));Assert.Equal("V",volts.Attributes.OfType<UnitAttribute>().Single().Unit);
        Assert.True(volts.Attributes.OfType<DisplayAttribute>().Single().Order>0);
        var clock=TypeData.GetTypeData(new DigitalIoProgramClockFrequencyStep()).GetMember("MaximumError");Assert.Equal("Hz",clock.Attributes.OfType<UnitAttribute>().Single().Unit);
        var route=new SwitchCloseChannelsStep{Channels="1-2"};var member=TypeData.GetTypeData(route).GetMember("RoutePreview");
        Assert.False(member.Writable);var preview=AnnotationCollection.Annotate(route).AnnotateMember(member,route);preview.Read();
        Assert.Contains("1: physical route unreported",preview.Get<IStringReadOnlyValueAnnotation>().Value);
        var presentation=TypeData.GetTypeData(new DmmInstrument()).GetMember("Presentation");Assert.False(presentation.Attributes.OfType<BrowsableAttribute>().Single().Browsable);
        step.LevelVolts=double.NaN;Assert.False(string.IsNullOrEmpty(step.Error));
    }
    [Fact]
    public void PulseWidthEditorUsesClosedChoicesAndExplicitReadbackTolerance()
    {
        var step = new OscilloscopeConfigurePulseWidthTriggerStep { Instrument = new OscilloscopeInstrument() };
        var type = TypeData.GetTypeData(step);
        void Choices<T>(string name) where T : struct, Enum
        {
            var annotation = AnnotationCollection.Annotate(step).AnnotateMember(type.GetMember(name), step);
            annotation.Read();
            Assert.Equal(Enum.GetValues<T>(), annotation.Get<IAvailableValuesAnnotation>().AvailableValues.Cast<T>());
        }
        Choices<PulseTriggerSource>(nameof(step.Source));
        Choices<PulsePolarity>(nameof(step.Polarity));
        Choices<PulseWidthCondition>(nameof(step.Condition));
        foreach (var (name, unit) in new[] { (nameof(step.WidthSeconds), "s"), (nameof(step.LevelVolts), "V"), (nameof(step.MaximumErrorSeconds), "s") })
            Assert.Equal(unit, type.GetMember(name).Attributes.OfType<UnitAttribute>().Single().Unit);
        Assert.Equal(0, step.MaximumErrorSeconds);
        Assert.True(string.IsNullOrEmpty(step.Error), step.Error);
        step.WidthSeconds = 0;
        Assert.False(string.IsNullOrEmpty(step.Error));
        step.WidthSeconds = 0.010;
        step.MaximumErrorSeconds = -1;
        Assert.False(string.IsNullOrEmpty(step.Error));
        step.MaximumErrorSeconds = 0;
        step.LevelVolts = double.NaN;
        Assert.False(string.IsNullOrEmpty(step.Error));
        step.LevelVolts = -0.5;
        Assert.True(string.IsNullOrEmpty(step.Error), step.Error);
        step.Condition = (PulseWidthCondition)99;
        Assert.False(string.IsNullOrEmpty(step.Error));
    }
}
