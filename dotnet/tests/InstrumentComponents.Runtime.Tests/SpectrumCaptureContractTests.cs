using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
namespace InstrumentComponents.Runtime.Tests;
public sealed class SpectrumCaptureContractTests
{
    private static SpectrumCapture Capture()=>new([100,200],[-42,-37],100,200,10,null,null,-10,5,AmplitudeUnit:SpectrumAmplitudeUnit.Dbv,ReportedSweepTimeSeconds:1014);
    [Fact]
    public void ExistingCompiledAmplitudeClientKeepsItsReplyKindNumber()
    {
        const int compiledClientAmplitudeKind=9; // Published0.4 enum constant embedded in client IL.
        Assert.Equal(compiledClientAmplitudeKind,(int)new FunctionGeneratorReadAmplitudeRequest().Result.Kind);
        Assert.NotEqual(compiledClientAmplitudeKind,(int)new SpectrumAnalyzerFetchSpectrumRequest().Result.Kind);
    }
    [Fact]
    public void UnitAwareCaptureSnapshotsCollectionsAndPreservesUnit()
    {
        double[] frequency=[100,200],amplitude=[-42,-37];
        var source=Capture() with{FrequencyHz=frequency,Amplitudes=amplitude};
        var reply=new CatalogReply.Capture(source).OwnedCopy();reply.Validate(new SpectrumAnalyzerFetchSpectrumRequest());
        frequency[0]=999;amplitude[0]=999;
        var owned=reply.IntoSpectrumCapture();Assert.Equal(100,owned.FrequencyHz[0]);Assert.Equal(-42,owned.Amplitudes[0]);Assert.Equal(SpectrumAmplitudeUnit.Dbv,owned.AmplitudeUnit);
        Assert.Throws<DriverException>(()=>reply.Validate(new SpectrumAnalyzerFetchTraceRequest()));
    }
    [Fact]
    public void InvalidUnitAndPowerProvenanceCannotBePublishedAsVoltage()
    {
        foreach(var value in new[]{Capture() with{AmplitudeUnit=(SpectrumAmplitudeUnit)99},Capture() with{DbmCalibrationImpedanceOhms=50},Capture() with{ReportedSweepTimeSeconds=double.NaN},Capture() with{ReportedSweepTimeSeconds=0},Capture() with{Amplitudes=new[]{double.PositiveInfinity,-37}},Capture() with{FrequencyHz=new[]{200.0,100.0}}})
        {
            Assert.False(value.IsValid());var error=Assert.Throws<DriverException>(()=>new CatalogReply.Capture(value).OwnedCopy());Assert.Equal(DriverErrorKind.DriverContractViolation,error.Kind);
        }
        Assert.True((Capture() with{AmplitudeUnit=SpectrumAmplitudeUnit.Dbm,DbmCalibrationImpedanceOhms=50}).IsValid());
    }
    [Fact]
    public void NewGeneratedRequestsAndSemanticDomainsStayTyped()
    {
        new CounterSetTimeIntervalStopDelayRequest(null).Validate();new CounterSetTimeIntervalStopDelayRequest(.00101).Validate();
        Assert.Throws<DriverException>(()=>new CounterSetTimeIntervalStopDelayRequest(double.NaN).Validate());
        Assert.Throws<DriverException>(()=>new SpectrumAnalyzerSetReferenceLevelRequest(-20,(SpectrumAmplitudeUnit)99).Validate());
        Assert.Equal(new[]{"Dbm","Dbv"},ParameterKind.SpectrumAmplitudeUnit.SemanticValues());
        Assert.Equal((ReplyKind.SpectrumCapture,Unit.Unknown),new SpectrumAnalyzerFetchSpectrumRequest().Result);
    }
}
