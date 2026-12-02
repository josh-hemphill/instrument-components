using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Scpi;
using InstrumentComponents.Scpi.Procedural;
using InstrumentComponents.TestKit;
namespace InstrumentComponents.Runtime.Tests;
public sealed class ProceduralPlanTests
{
    private sealed class Plan(IReadOnlyList<MessageStep> steps):IMessageEngine {
        public IReadOnlySet<Operation> Operations=>new HashSet<Operation>{Operation.CatalogSwitchOpenAll};
        public IReadOnlyList<MessageStep> Prepare(CatalogRequest request)=>steps;
    }
    private static readonly DriverOpenContext Context=new(new(new("scpi","synthetic"),new()),ConnectionOwnership.Owned);
    [Theory][InlineData(false)][InlineData(true)]
    public async Task MissingStatusDecoderAndSkippedInvalidBudgetsRejectBeforeAnyTraffic(bool native){
        foreach(var invalid in new[]{new MessageStep("",Action:MessageAction.ReadStatus,Duration:TimeSpan.FromSeconds(1)),new MessageStep("record?",MaxBytes:int.MaxValue,EndOfMessage:true,Decode:b=>null,When:()=>false)}){
            var script=new Script([ScriptStep.Close()],new(1000000,EndOfMessage:true,RawMessages:true,StatusByte:true));var engine=new Plan([new("must-not-write"),invalid]);DriverException? error;
            if(native){var d=new AsyncMessageDevice(engine,await script.OpenAsync(Context),ConnectionOwnership.Owned);error=await Assert.ThrowsAsync<DriverException>(()=>d.InvokeAsync(new SwitchOpenAllRequest()).AsTask());d.Dispose();}
            else{var d=new MessageDevice(engine,script.Open(Context),ConnectionOwnership.Owned);error=Assert.Throws<DriverException>(()=>d.Invoke(new SwitchOpenAllRequest()));d.Dispose();}
            Assert.Contains(error.Kind,new[]{DriverErrorKind.DriverContractViolation,DriverErrorKind.UnsupportedOperation});script.AssertComplete();Assert.Equal(new[]{"close:"},script.Events);
        }
    }
    [Theory][InlineData(false,false)][InlineData(false,true)][InlineData(true,false)][InlineData(true,true)]
    public async Task CompleteGuardAndMutatingQueryHaveDifferentRecoverySemantics(bool native,bool mutates){
        var script=new Script((mutates?new[]{ScriptStep.Query("guard?","1")}:new[]{ScriptStep.Query("guard?","1"),ScriptStep.Query("guard?","1")}).Append(ScriptStep.Close()));var engine=new Plan([new("guard?",_=>throw new DriverException(DriverErrorKind.InvalidArgument,"Known completed guard refusal"),MutatesState:mutates)]);
        var kinds=new[]{mutates?DriverErrorKind.Device:DriverErrorKind.InvalidArgument,mutates?DriverErrorKind.SessionNeedsRecovery:DriverErrorKind.InvalidArgument};
        if(native){var d=new AsyncMessageDevice(engine,await script.OpenAsync(Context),ConnectionOwnership.Owned);foreach(var kind in kinds)Assert.Equal(kind,(await Assert.ThrowsAsync<DriverException>(()=>d.InvokeAsync(new SwitchOpenAllRequest()).AsTask())).Kind);d.Dispose();}
        else{var d=new MessageDevice(engine,script.Open(Context),ConnectionOwnership.Owned);foreach(var kind in kinds)Assert.Equal(kind,Assert.Throws<DriverException>(()=>d.Invoke(new SwitchOpenAllRequest())).Kind);d.Dispose();}script.AssertComplete();
    }
    [Fact]public void AmplitudeProviderMustMatchUnitToleranceAndVoltagePositivity(){
        var request=new FunctionGeneratorProgramAmplitudeRequest(-10,AmplitudeUnit.Dbm,.01);
        foreach(var actual in new[]{new AmplitudeReading(-10,AmplitudeUnit.Vrms),new AmplitudeReading(-9.9,AmplitudeUnit.Dbm)})Assert.Equal(DriverErrorKind.DriverContractViolation,Assert.Throws<DriverException>(()=>new CatalogReply.Amplitude(actual).Validate(request)).Kind);
        new CatalogReply.Amplitude(new(-10,AmplitudeUnit.Dbm)).Validate(request);
        foreach(var unit in new[]{AmplitudeUnit.Vpp,AmplitudeUnit.Vrms})Assert.Throws<DriverException>(()=>new CatalogReply.Amplitude(new(-1,unit)).Validate(new FunctionGeneratorReadAmplitudeRequest()));
    }
}
