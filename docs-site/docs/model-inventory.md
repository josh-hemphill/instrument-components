# Model qualification inventory

**Rust sync drivers · 0.4.0-alpha.4**
The 92 rows below describe exact identity rules from 45 generated and 16
commissioned factory registrations. Aliases can give one model several rows.
Each row lists a possible match, without proving that an operation runs.

Both columns start at **unknown**. This inventory reads declarations without
opening a session. It credits no mock runs or physical tests. Unknown means
that this page has no reviewed evidence for that scope. It does not mean
a test failed. Never transfer results between aliases, registrations, options,
channels, firmware, transports, language bindings or builds.

## Find a registration

Match the manufacturer, model and scheme. Then look up the ID under
[commissioned operations](#operations-declared-by-commissioned-factories) or
[generated operations](#operations-declared-by-generated-factories).
A commissioned factory needs explicit configuration. The lists below describe
factory declarations. Actual operations depend on the binding and session.
The `legacy::` prefix distinguishes older API operations from catalog names.

- **34980A** uses a synthetic switch, input and output ports, a clock and
  a counter. Both chassis-wide permissions are set for declaration inspection
  only. No chassis action ran. Real bindings may expose a subset.
- **Generated power supplies** use default profiles without inventory overrides.
  Binding outputs can add `DcPowerSupplyChannelCount` at configuration time.
- **33210A and 33220A** share IDs across registration types. The generated
  alternatives declare identity queries only.
- **E36312A** appears under Keithley and Keysight. Treat the Keithley hint
  as disputed and confirm identity independently before selecting a driver.
- **AFG31000** is a separate generated entry. It cannot establish support
  for either exact AFG3022B or AFG31022 factory.

| Manufacturer | Model | Scheme | Registration | Driver ID | Mock | Hardware |
| --- | --- | --- | --- | --- | --- | --- |
| Agilent | 33210A | scpi | commissioned | `keysight.33210a` | unknown | unknown |
| Agilent | 33210A | scpi | generated | `keysight.33210a` | unknown | unknown |
| Agilent | 33220A | scpi | commissioned | `keysight.33220a` | unknown | unknown |
| Agilent | 33220A | scpi | generated | `keysight.33220a` | unknown | unknown |
| Agilent Technologies | 33120A | scpi | commissioned | `keysight.33120a` | unknown | unknown |
| Agilent Technologies | 33210A | scpi | commissioned | `keysight.33210a` | unknown | unknown |
| Agilent Technologies | 33210A | scpi | generated | `keysight.33210a` | unknown | unknown |
| Agilent Technologies | 33220A | scpi | commissioned | `keysight.33220a` | unknown | unknown |
| Agilent Technologies | 33220A | scpi | generated | `keysight.33220a` | unknown | unknown |
| Agilent Technologies | 34401A | scpi | commissioned | `keysight.34401a` | unknown | unknown |
| Agilent Technologies | 34980A | scpi | commissioned | `keysight.34980a` | unknown | unknown |
| Agilent Technologies | 3585B | hpib | commissioned | `keysight.hp3585b` | unknown | unknown |
| Agilent Technologies | 53131A | scpi | generated | `keysight.53131a` | unknown | unknown |
| Agilent Technologies | 53132A | scpi | commissioned | `keysight.53132a` | unknown | unknown |
| Agilent Technologies | E3640A | scpi | generated | `keysight.e3640a` | unknown | unknown |
| Agilent Technologies | U2000A | scpi | generated | `keysight.u2000a` | unknown | unknown |
| HEWLETT-PACKARD | 33120A | scpi | commissioned | `keysight.33120a` | unknown | unknown |
| HEWLETT-PACKARD | 34401A | scpi | commissioned | `keysight.34401a` | unknown | unknown |
| HEWLETT-PACKARD | 3585B | hpib | commissioned | `keysight.hp3585b` | unknown | unknown |
| HEWLETT-PACKARD | 53132A | scpi | commissioned | `keysight.53132a` | unknown | unknown |
| HP | 33120A | scpi | commissioned | `keysight.33120a` | unknown | unknown |
| HP | 34401A | scpi | commissioned | `keysight.34401a` | unknown | unknown |
| HP | 3497A | hpib | commissioned | `keysight.hp3497a` | unknown | unknown |
| HP | 3585B | hpib | commissioned | `keysight.hp3585b` | unknown | unknown |
| HP | 53132A | scpi | commissioned | `keysight.53132a` | unknown | unknown |
| HP | 5334A | hpib | commissioned | `keysight.hp5334a` | unknown | unknown |
| HP | 5334B | hpib | commissioned | `keysight.hp5334b` | unknown | unknown |
| HP | 8920A | hpib | commissioned | `keysight.hp8920a` | unknown | unknown |
| HP | 8920B | hpib | commissioned | `keysight.hp8920b` | unknown | unknown |
| HP | 8921A | hpib | commissioned | `keysight.hp8921a` | unknown | unknown |
| Hewlett-Packard | 3497A | hpib | commissioned | `keysight.hp3497a` | unknown | unknown |
| Hewlett-Packard | 5334A | hpib | commissioned | `keysight.hp5334a` | unknown | unknown |
| Hewlett-Packard | 5334B | hpib | commissioned | `keysight.hp5334b` | unknown | unknown |
| Hewlett-Packard | 8920A | hpib | commissioned | `keysight.hp8920a` | unknown | unknown |
| Hewlett-Packard | 8920B | hpib | commissioned | `keysight.hp8920b` | unknown | unknown |
| Hewlett-Packard | 8921A | hpib | commissioned | `keysight.hp8921a` | unknown | unknown |
| Keithley Instruments | 2000 | scpi | generated | `keithley.2000` | unknown | unknown |
| Keithley Instruments | 2602B | scpi | generated | `keithley.2602b` | unknown | unknown |
| Keithley Instruments | 3706A | scpi | generated | `keithley.3706a` | unknown | unknown |
| Keithley Instruments | 707B | scpi | generated | `keithley.707b` | unknown | unknown |
| Keithley Instruments | DMM6500 | scpi | generated | `keithley.dmm6500` | unknown | unknown |
| Keithley Instruments | E36312A | scpi | generated | `keithley.e36312a` | unknown | unknown |
| Keysight | 33210A | scpi | commissioned | `keysight.33210a` | unknown | unknown |
| Keysight | 33210A | scpi | generated | `keysight.33210a` | unknown | unknown |
| Keysight | 33220A | scpi | commissioned | `keysight.33220a` | unknown | unknown |
| Keysight | 33220A | scpi | generated | `keysight.33220a` | unknown | unknown |
| Keysight Technologies | 33210A | scpi | commissioned | `keysight.33210a` | unknown | unknown |
| Keysight Technologies | 33210A | scpi | generated | `keysight.33210a` | unknown | unknown |
| Keysight Technologies | 33220A | scpi | commissioned | `keysight.33220a` | unknown | unknown |
| Keysight Technologies | 33220A | scpi | generated | `keysight.33220a` | unknown | unknown |
| Keysight Technologies | 33522B | scpi | generated | `keysight.33522b` | unknown | unknown |
| Keysight Technologies | 33622A | scpi | generated | `keysight.33622a` | unknown | unknown |
| Keysight Technologies | 34401A | scpi | commissioned | `keysight.34401a` | unknown | unknown |
| Keysight Technologies | 34410A | scpi | generated | `keysight.34410a` | unknown | unknown |
| Keysight Technologies | 34461A | scpi | generated | `keysight.34461a` | unknown | unknown |
| Keysight Technologies | 34465A | scpi | generated | `keysight.34465a` | unknown | unknown |
| Keysight Technologies | 34970A | scpi | generated | `keysight.34970a` | unknown | unknown |
| Keysight Technologies | 34972A | scpi | generated | `keysight.34972a` | unknown | unknown |
| Keysight Technologies | 34980A | scpi | commissioned | `keysight.34980a` | unknown | unknown |
| Keysight Technologies | 53132A | scpi | commissioned | `keysight.53132a` | unknown | unknown |
| Keysight Technologies | 53220A | scpi | generated | `keysight.53220a` | unknown | unknown |
| Keysight Technologies | 53230A | scpi | generated | `keysight.53230a` | unknown | unknown |
| Keysight Technologies | DSOX2024A | scpi | generated | `keysight.dsox2024a` | unknown | unknown |
| Keysight Technologies | DSOX3024T | scpi | generated | `keysight.dsox3024t` | unknown | unknown |
| Keysight Technologies | E36312A | scpi | generated | `keysight.e36312a` | unknown | unknown |
| Keysight Technologies | E3631A | scpi | generated | `keysight.e3631a` | unknown | unknown |
| Keysight Technologies | N6705C | scpi | generated | `keysight.n6705c` | unknown | unknown |
| Keysight Technologies | N9010B | scpi | generated | `keysight.n9010b` | unknown | unknown |
| Keysight Technologies | N9020B | scpi | generated | `keysight.n9020b` | unknown | unknown |
| Keysight Technologies | N9030B | scpi | generated | `keysight.n9030b` | unknown | unknown |
| Keysight Technologies | U2000A | scpi | generated | `keysight.u2000a` | unknown | unknown |
| Keysight Technologies | U2001A | scpi | generated | `keysight.u2001a` | unknown | unknown |
| Keysight Technologies | U2002A | scpi | generated | `keysight.u2002a` | unknown | unknown |
| Keysight Technologies | U2004A | scpi | generated | `keysight.u2004a` | unknown | unknown |
| Rigol Technologies | DG4102 | scpi | generated | `rigol.dg4102` | unknown | unknown |
| Rigol Technologies | DP832 | scpi | generated | `rigol.dp832` | unknown | unknown |
| Rigol Technologies | DS1054Z | scpi | generated | `rigol.ds1054z` | unknown | unknown |
| Rigol Technologies | DSA815 | scpi | generated | `rigol.dsa815` | unknown | unknown |
| Rigol Technologies | DSA832 | scpi | generated | `rigol.dsa832` | unknown | unknown |
| Rigol Technologies | MSO5074 | scpi | generated | `rigol.mso5074` | unknown | unknown |
| Siglent Technologies | SDG2042X | scpi | generated | `siglent.sdg2042x` | unknown | unknown |
| Siglent Technologies | SDS1104X-E | scpi | generated | `siglent.sds1104x-e` | unknown | unknown |
| Siglent Technologies | SPD3303X | scpi | generated | `siglent.spd3303x` | unknown | unknown |
| Siglent Technologies | SSA3021X | scpi | generated | `siglent.ssa3021x` | unknown | unknown |
| TEKTRONIX | AFG3022B | scpi | commissioned | `tektronix.afg3022b` | unknown | unknown |
| TEKTRONIX | AFG31022 | scpi | commissioned | `tektronix.afg31022` | unknown | unknown |
| TEKTRONIX | TDS 1002 | scpi | commissioned | `tektronix.tds1002` | unknown | unknown |
| TEKTRONIX | TDS1002 | scpi | commissioned | `tektronix.tds1002` | unknown | unknown |
| Tektronix | AFG31000 | scpi | generated | `tektronix.afg31000` | unknown | unknown |
| Tektronix | FCA3100 | scpi | generated | `tektronix.fca3100` | unknown | unknown |
| Tektronix | MDO3024 | scpi | generated | `tektronix.mdo3024` | unknown | unknown |
| Tektronix | RSA306B | scpi | generated | `tektronix.rsa306b` | unknown | unknown |

## Operations declared by commissioned factories

- **`keysight.33120a`** — `FunctionGeneratorSetFrequency`, `FunctionGeneratorSetAmplitude`, `FunctionGeneratorSetOffset`, `FunctionGeneratorReadFrequency`
- **`keysight.33210a`** — `FunctionGeneratorSetWaveform`, `FunctionGeneratorSetFrequency`, `FunctionGeneratorSetAmplitude`, `FunctionGeneratorSetOffset`, `FunctionGeneratorSetDutyCycle`, `FunctionGeneratorSetLoad`, `FunctionGeneratorOutputEnable`, `FunctionGeneratorSetBurstCount`, `FunctionGeneratorSetBurstState`, `FunctionGeneratorSetBurstTriggerSource`, `FunctionGeneratorReadFrequency`, `QueryIdentity`, `Reset`, `ClearStatus`, `DeviceClear`, `FunctionGeneratorSetAmplitudeUnit`, `FunctionGeneratorProgramAmplitude`, `FunctionGeneratorSetPulseWidth`, `FunctionGeneratorSetPulseTransition`, `FunctionGeneratorSetRampSymmetry`, `FunctionGeneratorSetSyncOutput`, `FunctionGeneratorSetOutputInverted`, `FunctionGeneratorReadOffset`, `FunctionGeneratorReadPulseWidth`, `FunctionGeneratorReadRampSymmetry`, `AbortAndReset`, `FunctionGeneratorReadAmplitude`, `FunctionGeneratorSetPulseDutyCycle`, `FunctionGeneratorSetPulseHold`
- **`keysight.33220a`** — `FunctionGeneratorSetWaveform`, `FunctionGeneratorSetFrequency`, `FunctionGeneratorSetAmplitude`, `FunctionGeneratorSetOffset`, `FunctionGeneratorSetDutyCycle`, `FunctionGeneratorSetLoad`, `FunctionGeneratorOutputEnable`, `FunctionGeneratorSetBurstCount`, `FunctionGeneratorSetBurstState`, `FunctionGeneratorSetBurstTriggerSource`, `FunctionGeneratorReadFrequency`, `QueryIdentity`, `Reset`, `ClearStatus`, `DeviceClear`, `FunctionGeneratorSetAmplitudeUnit`, `FunctionGeneratorProgramAmplitude`, `FunctionGeneratorSetPulseWidth`, `FunctionGeneratorSetPulseTransition`, `FunctionGeneratorSetRampSymmetry`, `FunctionGeneratorSetSyncOutput`, `FunctionGeneratorSetOutputInverted`, `FunctionGeneratorReadOffset`, `FunctionGeneratorReadPulseWidth`, `FunctionGeneratorReadRampSymmetry`, `AbortAndReset`, `FunctionGeneratorReadAmplitude`, `FunctionGeneratorSetPulseDutyCycle`, `FunctionGeneratorSetPulseHold`
- **`keysight.34401a`** — `DmmMeasureVoltageDc`, `DmmMeasureVoltageAc`, `DmmMeasureCurrentDc`, `DmmMeasureCurrentAc`, `DmmMeasureResistance`, `DmmMeasureResistance2Wire`, `DmmMeasureResistance4Wire`, `DmmInitiate`, `DmmFetch`, `DmmRead`, `Reset`, `ClearStatus`, `DeviceClear`, `Abort`, `DmmConfigureVoltageDcIntegration`, `DmmConfigureVoltageAcBandwidth`, `DmmArmImmediate`, `DmmReadNplc`, `DmmReadAcBandwidth`, `AbortAndReset`, `DmmSetAutoZero`, `DmmReadAutoZero`, `DmmSetDisplayEnabled`, `DmmReadDisplayEnabled`, `DmmSetMathEnabled`, `DmmReadMathEnabled`, `DmmBeginVoltageDcPolling`, `DmmPollVoltageDc`, `DmmEndVoltageDcPolling`
- **`keysight.34980a`** — `SwitchOpenAll`, `SwitchCloseChannel`, `SwitchOpenChannel`, `SwitchChannelIsClosed`, `DigitalIoReadByte`, `DigitalIoWriteByte`, `ClearStatus`, `DeviceClear`, `SwitchCloseChannels`, `SwitchOpenChannels`, `SwitchChannelsAreClosed`, `DigitalIoSetClockFrequency`, `DigitalIoReadClockFrequency`, `DigitalIoSetClockLevel`, `DigitalIoReadClockLevel`, `DigitalIoSetClockEnabled`, `DigitalIoReadClockEnabled`, `CounterMeasureFrequencyChannel`, `CounterMeasurePeriodChannel`, `CounterMeasurePulseWidthChannel`, `CounterMeasureDutyCycleChannel`, `CounterReadTotalizeChannel`, `CounterSetInputThreshold`, `DigitalIoProgramClockFrequency`, `SwitchOpenAllAnalogBuses`
- **`keysight.53132a`** — `CounterMeasureFrequency`, `CounterMeasurePeriod`, `CounterSetGateTime`, `CounterSelectChannel`, `Reset`, `ClearStatus`, `DeviceClear`, `Abort`, `CounterConfigureInput`, `CounterMeasureTimeInterval`, `AbortAndReset`, `CounterSetTimeIntervalStopDelay`, `CounterSetRelativeTriggerLevel`
- **`keysight.hp3497a`** — `DataAcquisitionMeasureVoltageDc`
- **`keysight.hp3585b`** — `SpectrumAnalyzerSetCenterFrequency`, `SpectrumAnalyzerSetSpan`, `SpectrumAnalyzerSetRbw`, `SpectrumAnalyzerSetVbw`, `SpectrumAnalyzerSetRefLevel`, `SpectrumAnalyzerMarkerPeak`, `SpectrumAnalyzerMarkerX`, `SpectrumAnalyzerMarkerY`, `SpectrumAnalyzerSweepContinuous`, `SpectrumAnalyzerSingleSweep`, `SpectrumAnalyzerWaitOpc`, `Reset`, `DeviceClear`, `SpectrumAnalyzerSetStartFrequency`, `SpectrumAnalyzerSetStopFrequency`, `SpectrumAnalyzerSetInputImpedance`, `SpectrumAnalyzerSetVerticalScale`, `SpectrumAnalyzerSetSweepTime`, `SpectrumAnalyzerSetInputRange`, `SpectrumAnalyzerSetTrackingOffset`, `SpectrumAnalyzerSetTrackingOffsetEnabled`, `SpectrumAnalyzerFetchTrace`, `SpectrumAnalyzerSetFrequencyRange`, `SpectrumAnalyzerManualPoint`, `SpectrumAnalyzerClearTrace`, `SpectrumAnalyzerClearDisplay`, `SpectrumAnalyzerSetReferenceLevel`, `SpectrumAnalyzerFetchSpectrum`, `SpectrumAnalyzerWaitOpcWithTimeout`, `SpectrumAnalyzerReadSweepComplete`, `SpectrumAnalyzerCaptureTimeTrace`, `SpectrumAnalyzerFetchCompletedTimeTrace`
- **`keysight.hp5334a`** — `CounterMeasureFrequency`, `CounterMeasurePeriod`, `CounterSetGateTime`, `CounterSelectChannel`, `Reset`, `CounterConfigureInput`, `CounterMeasureTimeInterval`, `legacy::Reset`
- **`keysight.hp5334b`** — `CounterMeasureFrequency`, `CounterMeasurePeriod`, `CounterSetGateTime`, `CounterSelectChannel`, `Reset`, `CounterConfigureInput`, `CounterMeasureTimeInterval`, `legacy::Reset`
- **`keysight.hp8920a`** — `RfSignalGeneratorConfigure`, `RfSignalGeneratorOutputEnable`, `RfSignalGeneratorOutputStateQuery`, `RfReceiverMeasureFrequency`, `RfReceiverMeasurePower`
- **`keysight.hp8920b`** — `RfSignalGeneratorConfigure`, `RfSignalGeneratorOutputEnable`, `RfSignalGeneratorOutputStateQuery`, `RfReceiverMeasureFrequency`, `RfReceiverMeasurePower`
- **`keysight.hp8921a`** — `RfSignalGeneratorConfigure`, `RfSignalGeneratorOutputEnable`, `RfSignalGeneratorOutputStateQuery`, `RfReceiverMeasureFrequency`, `RfReceiverMeasurePower`
- **`tektronix.afg3022b`** — `FunctionGeneratorSetWaveform`, `FunctionGeneratorSetFrequency`, `FunctionGeneratorSetAmplitude`, `FunctionGeneratorSetOffset`, `FunctionGeneratorSetLoad`, `FunctionGeneratorOutputEnable`, `FunctionGeneratorReadFrequency`, `QueryIdentity`, `FunctionGeneratorSetAmplitudeUnit`, `FunctionGeneratorProgramAmplitude`, `FunctionGeneratorSetRampSymmetry`, `FunctionGeneratorSetOutputInverted`, `FunctionGeneratorReadOffset`, `FunctionGeneratorReadRampSymmetry`, `FunctionGeneratorReadAmplitude`
- **`tektronix.afg31022`** — `FunctionGeneratorSetWaveform`, `FunctionGeneratorSetFrequency`, `FunctionGeneratorSetAmplitude`, `FunctionGeneratorSetOffset`, `FunctionGeneratorSetLoad`, `FunctionGeneratorOutputEnable`, `FunctionGeneratorReadFrequency`, `QueryIdentity`, `FunctionGeneratorSetAmplitudeUnit`, `FunctionGeneratorProgramAmplitude`, `FunctionGeneratorSetRampSymmetry`, `FunctionGeneratorSetOutputInverted`, `FunctionGeneratorReadOffset`, `FunctionGeneratorReadRampSymmetry`, `FunctionGeneratorReadAmplitude`
- **`tektronix.tds1002`** — `OscilloscopeSetTimebaseScale`, `OscilloscopeReadTimebaseScale`, `OscilloscopeSetChannelScale`, `OscilloscopeSetChannelDisplay`, `OscilloscopeSetChannelCoupling`, `OscilloscopeSetTriggerSource`, `OscilloscopeSetTriggerLevel`, `OscilloscopeSetTriggerSlope`, `OscilloscopeRun`, `OscilloscopeStop`, `OscilloscopeSingle`, `OscilloscopeMeasureVpp`, `OscilloscopeMeasureFrequency`, `Reset`, `ClearStatus`, `DeviceClear`, `OscilloscopeSetAcquisitionMode`, `OscilloscopeSetAverageCount`, `OscilloscopeSetTriggerCoupling`, `OscilloscopeSetChannelPosition`, `OscilloscopeSetChannelBandwidthLimit`, `OscilloscopeSetChannelInverted`, `OscilloscopeAutoset`, `OscilloscopeWaitSingle`, `OscilloscopeCaptureWaveform`, `OscilloscopeReadChannelPosition`, `OscilloscopeSetTriggerMode`, `OscilloscopeSetTriggerHoldoff`, `OscilloscopeReadTriggerHoldoff`, `OscilloscopeSetHorizontalView`, `OscilloscopeSetDelayedTimebaseScale`, `OscilloscopeReadDelayedTimebaseScale`, `OscilloscopeSetHorizontalPosition`, `OscilloscopeReadHorizontalPosition`, `OscilloscopeSetProbeFactor`, `OscilloscopeReadProbeFactor`

## Operations declared by generated factories

- **`keithley.2000`** — `DmmMeasureVoltageDc`, `DmmMeasureVoltageAc`, `DmmMeasureCurrentDc`, `DmmMeasureCurrentAc`, `DmmMeasureResistance`, `DmmMeasureResistance2Wire`, `DmmMeasureResistance4Wire`, `DmmMeasureTemperature`, `DmmConfigureVoltageDc`, `DmmConfigureVoltageAc`, `DmmConfigureCurrentDc`, `DmmConfigureCurrentAc`, `DmmConfigureResistance`, `DmmConfigureResistance4Wire`, `DmmInitiate`, `DmmFetch`, `DmmRead`, `DmmSoftwareTrigger`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::MeasureVoltageDc`, `legacy::Reset`, `legacy::Shutdown`
- **`keithley.2602b`** — `DmmMeasureVoltageDc`, `DmmMeasureVoltageAc`, `DmmMeasureCurrentDc`, `DmmMeasureCurrentAc`, `DmmMeasureResistance`, `DmmMeasureResistance2Wire`, `DmmMeasureResistance4Wire`, `DmmMeasureTemperature`, `DmmConfigureVoltageDc`, `DmmConfigureVoltageAc`, `DmmConfigureCurrentDc`, `DmmConfigureCurrentAc`, `DmmConfigureResistance`, `DmmConfigureResistance4Wire`, `DmmInitiate`, `DmmFetch`, `DmmRead`, `DmmSoftwareTrigger`, `DcPowerSupplySetVoltage`, `DcPowerSupplySetCurrentLimit`, `DcPowerSupplyOutputEnable`, `DcPowerSupplyOutputStateQuery`, `DcPowerSupplyOvpLevel`, `DcPowerSupplyOvpEnable`, `DcPowerSupplyOvpQuery`, `DcPowerSupplyReadVoltage`, `DcPowerSupplyReadCurrent`, `DcPowerSupplySetSenseMode`, `QueryIdentity`, `Reset`, `legacy::MeasureVoltageDc`, `legacy::SetVoltage`, `legacy::ReadVoltage`, `legacy::OutputEnable`, `legacy::RemoteSense`, `legacy::Reset`
- **`keithley.3706a`** — `SwitchCloseRoute`, `SwitchOpenRoute`, `SwitchIsClosed`, `SwitchOpenAll`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::Reset`, `legacy::Shutdown`
- **`keithley.707b`** — `SwitchCloseRoute`, `SwitchOpenRoute`, `SwitchIsClosed`, `SwitchOpenAll`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::Reset`, `legacy::Shutdown`
- **`keithley.dmm6500`** — `DmmMeasureVoltageDc`, `DmmMeasureVoltageAc`, `DmmMeasureCurrentDc`, `DmmMeasureCurrentAc`, `DmmMeasureResistance`, `DmmMeasureResistance2Wire`, `DmmMeasureResistance4Wire`, `DmmMeasureTemperature`, `DmmConfigureVoltageDc`, `DmmConfigureVoltageAc`, `DmmConfigureCurrentDc`, `DmmConfigureCurrentAc`, `DmmConfigureResistance`, `DmmConfigureResistance4Wire`, `DmmInitiate`, `DmmFetch`, `DmmRead`, `DmmSoftwareTrigger`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::MeasureVoltageDc`, `legacy::Reset`, `legacy::Shutdown`
- **`keithley.e36312a`** — `DcPowerSupplySetVoltage`, `DcPowerSupplySetCurrentLimit`, `DcPowerSupplyOutputEnable`, `DcPowerSupplyOutputStateQuery`, `DcPowerSupplyOvpLevel`, `DcPowerSupplyOvpEnable`, `DcPowerSupplyOvpQuery`, `DcPowerSupplyReadVoltage`, `DcPowerSupplyReadCurrent`, `DcPowerSupplySetSenseMode`, `QueryIdentity`, `Reset`, `legacy::SetVoltage`, `legacy::ReadVoltage`, `legacy::OutputEnable`, `legacy::RemoteSense`, `legacy::Reset`
- **`keysight.33210a`** — `QueryIdentity`
- **`keysight.33220a`** — `QueryIdentity`
- **`keysight.33522b`** — `FunctionGeneratorSetWaveform`, `FunctionGeneratorSetFrequency`, `FunctionGeneratorSetAmplitude`, `FunctionGeneratorSetOffset`, `FunctionGeneratorSetDutyCycle`, `FunctionGeneratorSetLoad`, `FunctionGeneratorOutputEnable`, `FunctionGeneratorSetBurstCount`, `FunctionGeneratorSetBurstState`, `FunctionGeneratorSetBurstTriggerSource`, `FunctionGeneratorReadFrequency`, `QueryIdentity`, `Reset`, `legacy::Reset`
- **`keysight.33622a`** — `FunctionGeneratorSetWaveform`, `FunctionGeneratorSetFrequency`, `FunctionGeneratorSetAmplitude`, `FunctionGeneratorSetOffset`, `FunctionGeneratorSetDutyCycle`, `FunctionGeneratorSetLoad`, `FunctionGeneratorOutputEnable`, `FunctionGeneratorSetBurstCount`, `FunctionGeneratorSetBurstState`, `FunctionGeneratorSetBurstTriggerSource`, `FunctionGeneratorReadFrequency`, `QueryIdentity`, `Reset`, `legacy::Reset`
- **`keysight.34410a`** — `DmmMeasureVoltageDc`, `DmmMeasureVoltageAc`, `DmmMeasureCurrentDc`, `DmmMeasureCurrentAc`, `DmmMeasureResistance`, `DmmMeasureResistance2Wire`, `DmmMeasureResistance4Wire`, `DmmMeasureTemperature`, `DmmConfigureVoltageDc`, `DmmConfigureVoltageAc`, `DmmConfigureCurrentDc`, `DmmConfigureCurrentAc`, `DmmConfigureResistance`, `DmmConfigureResistance4Wire`, `DmmInitiate`, `DmmFetch`, `DmmRead`, `DmmSoftwareTrigger`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::MeasureVoltageDc`, `legacy::Reset`, `legacy::Shutdown`
- **`keysight.34461a`** — `DmmMeasureVoltageDc`, `DmmMeasureVoltageAc`, `DmmMeasureCurrentDc`, `DmmMeasureCurrentAc`, `DmmMeasureResistance`, `DmmMeasureResistance2Wire`, `DmmMeasureResistance4Wire`, `DmmMeasureTemperature`, `DmmConfigureVoltageDc`, `DmmConfigureVoltageAc`, `DmmConfigureCurrentDc`, `DmmConfigureCurrentAc`, `DmmConfigureResistance`, `DmmConfigureResistance4Wire`, `DmmInitiate`, `DmmFetch`, `DmmRead`, `DmmSoftwareTrigger`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::MeasureVoltageDc`, `legacy::Reset`, `legacy::Shutdown`
- **`keysight.34465a`** — `DmmMeasureVoltageDc`, `DmmMeasureVoltageAc`, `DmmMeasureCurrentDc`, `DmmMeasureCurrentAc`, `DmmMeasureResistance`, `DmmMeasureResistance2Wire`, `DmmMeasureResistance4Wire`, `DmmMeasureTemperature`, `DmmConfigureVoltageDc`, `DmmConfigureVoltageAc`, `DmmConfigureCurrentDc`, `DmmConfigureCurrentAc`, `DmmConfigureResistance`, `DmmConfigureResistance4Wire`, `DmmInitiate`, `DmmFetch`, `DmmRead`, `DmmSoftwareTrigger`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::MeasureVoltageDc`, `legacy::Reset`, `legacy::Shutdown`
- **`keysight.34970a`** — `SwitchCloseRoute`, `SwitchOpenRoute`, `SwitchIsClosed`, `SwitchOpenAll`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::Reset`, `legacy::Shutdown`
- **`keysight.34972a`** — `SwitchCloseRoute`, `SwitchOpenRoute`, `SwitchIsClosed`, `SwitchOpenAll`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::Reset`, `legacy::Shutdown`
- **`keysight.53131a`** — `CounterMeasureFrequency`, `CounterMeasurePeriod`, `CounterSetGateTime`, `CounterSelectChannel`, `CounterResetTotalize`, `CounterReadTotalize`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::Reset`, `legacy::Shutdown`
- **`keysight.53220a`** — `CounterMeasureFrequency`, `CounterMeasurePeriod`, `CounterSetGateTime`, `CounterSelectChannel`, `CounterResetTotalize`, `CounterReadTotalize`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::Reset`, `legacy::Shutdown`
- **`keysight.53230a`** — `CounterMeasureFrequency`, `CounterMeasurePeriod`, `CounterSetGateTime`, `CounterSelectChannel`, `CounterResetTotalize`, `CounterReadTotalize`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::Reset`, `legacy::Shutdown`
- **`keysight.dsox2024a`** — `OscilloscopeSetTimebaseScale`, `OscilloscopeReadTimebaseScale`, `OscilloscopeSetChannelScale`, `OscilloscopeSetChannelDisplay`, `OscilloscopeSetChannelCoupling`, `OscilloscopeSetTriggerSource`, `OscilloscopeSetTriggerLevel`, `OscilloscopeSetTriggerSlope`, `OscilloscopeRun`, `OscilloscopeStop`, `OscilloscopeSingle`, `OscilloscopeMeasureVpp`, `OscilloscopeMeasureFrequency`, `OscilloscopeCaptureVoltageTrace`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::Reset`, `legacy::Shutdown`
- **`keysight.dsox3024t`** — `OscilloscopeSetTimebaseScale`, `OscilloscopeReadTimebaseScale`, `OscilloscopeSetChannelScale`, `OscilloscopeSetChannelDisplay`, `OscilloscopeSetChannelCoupling`, `OscilloscopeSetTriggerSource`, `OscilloscopeSetTriggerLevel`, `OscilloscopeSetTriggerSlope`, `OscilloscopeRun`, `OscilloscopeStop`, `OscilloscopeSingle`, `OscilloscopeMeasureVpp`, `OscilloscopeMeasureFrequency`, `OscilloscopeCaptureVoltageTrace`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::Reset`, `legacy::Shutdown`
- **`keysight.e36312a`** — `DcPowerSupplySetVoltage`, `DcPowerSupplySetCurrentLimit`, `DcPowerSupplyOutputEnable`, `DcPowerSupplyOutputStateQuery`, `DcPowerSupplyOvpLevel`, `DcPowerSupplyOvpEnable`, `DcPowerSupplyOvpQuery`, `DcPowerSupplyReadVoltage`, `DcPowerSupplyReadCurrent`, `DcPowerSupplySetSenseMode`, `QueryIdentity`, `Reset`, `legacy::SetVoltage`, `legacy::ReadVoltage`, `legacy::OutputEnable`, `legacy::RemoteSense`, `legacy::Reset`
- **`keysight.e3631a`** — `DcPowerSupplySetVoltage`, `DcPowerSupplySetCurrentLimit`, `DcPowerSupplyOutputEnable`, `DcPowerSupplyOutputStateQuery`, `DcPowerSupplyOvpLevel`, `DcPowerSupplyOvpEnable`, `DcPowerSupplyOvpQuery`, `DcPowerSupplyReadVoltage`, `DcPowerSupplyReadCurrent`, `DcPowerSupplySetSenseMode`, `QueryIdentity`, `Reset`, `legacy::SetVoltage`, `legacy::ReadVoltage`, `legacy::OutputEnable`, `legacy::RemoteSense`, `legacy::Reset`
- **`keysight.e3640a`** — `DcPowerSupplySetVoltage`, `DcPowerSupplySetCurrentLimit`, `DcPowerSupplyOutputEnable`, `DcPowerSupplyOutputStateQuery`, `DcPowerSupplyOvpLevel`, `DcPowerSupplyOvpEnable`, `DcPowerSupplyOvpQuery`, `DcPowerSupplyReadVoltage`, `DcPowerSupplyReadCurrent`, `DcPowerSupplySetSenseMode`, `QueryIdentity`, `Reset`, `legacy::SetVoltage`, `legacy::ReadVoltage`, `legacy::OutputEnable`, `legacy::RemoteSense`, `legacy::Reset`
- **`keysight.n6705c`** — `DcPowerSupplySetVoltage`, `DcPowerSupplySetCurrentLimit`, `DcPowerSupplyOutputEnable`, `DcPowerSupplyOutputStateQuery`, `DcPowerSupplyOvpLevel`, `DcPowerSupplyOvpEnable`, `DcPowerSupplyOvpQuery`, `DcPowerSupplyReadVoltage`, `DcPowerSupplyReadCurrent`, `QueryIdentity`, `Reset`, `legacy::SetVoltage`, `legacy::ReadVoltage`, `legacy::OutputEnable`, `legacy::Reset`
- **`keysight.n9010b`** — `SpectrumAnalyzerSetCenterFrequency`, `SpectrumAnalyzerSetSpan`, `SpectrumAnalyzerSetRbw`, `SpectrumAnalyzerSetVbw`, `SpectrumAnalyzerSetRefLevel`, `SpectrumAnalyzerFetchTraceAscii`, `SpectrumAnalyzerMarkerPeak`, `SpectrumAnalyzerMarkerX`, `SpectrumAnalyzerMarkerY`, `SpectrumAnalyzerSweepContinuous`, `SpectrumAnalyzerSingleSweep`, `SpectrumAnalyzerWaitOpc`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::Reset`, `legacy::Shutdown`
- **`keysight.n9020b`** — `SpectrumAnalyzerSetCenterFrequency`, `SpectrumAnalyzerSetSpan`, `SpectrumAnalyzerSetRbw`, `SpectrumAnalyzerSetVbw`, `SpectrumAnalyzerSetRefLevel`, `SpectrumAnalyzerFetchTraceAscii`, `SpectrumAnalyzerMarkerPeak`, `SpectrumAnalyzerMarkerX`, `SpectrumAnalyzerMarkerY`, `SpectrumAnalyzerSweepContinuous`, `SpectrumAnalyzerSingleSweep`, `SpectrumAnalyzerWaitOpc`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::Reset`, `legacy::Shutdown`
- **`keysight.n9030b`** — `SpectrumAnalyzerSetCenterFrequency`, `SpectrumAnalyzerSetSpan`, `SpectrumAnalyzerSetRbw`, `SpectrumAnalyzerSetVbw`, `SpectrumAnalyzerSetRefLevel`, `SpectrumAnalyzerFetchTraceAscii`, `SpectrumAnalyzerMarkerPeak`, `SpectrumAnalyzerMarkerX`, `SpectrumAnalyzerMarkerY`, `SpectrumAnalyzerSweepContinuous`, `SpectrumAnalyzerSingleSweep`, `SpectrumAnalyzerWaitOpc`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::Reset`, `legacy::Shutdown`
- **`keysight.u2000a`** — `PowerMeterConfigureMeasurement`, `PowerMeterInitiate`, `PowerMeterFetch`, `PowerMeterRead`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::Reset`, `legacy::Shutdown`
- **`keysight.u2001a`** — `PowerMeterConfigureMeasurement`, `PowerMeterInitiate`, `PowerMeterFetch`, `PowerMeterRead`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::Reset`, `legacy::Shutdown`
- **`keysight.u2002a`** — `PowerMeterConfigureMeasurement`, `PowerMeterInitiate`, `PowerMeterFetch`, `PowerMeterRead`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::Reset`, `legacy::Shutdown`
- **`keysight.u2004a`** — `PowerMeterConfigureMeasurement`, `PowerMeterInitiate`, `PowerMeterFetch`, `PowerMeterRead`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::Reset`, `legacy::Shutdown`
- **`rigol.dg4102`** — `FunctionGeneratorSetWaveform`, `FunctionGeneratorSetFrequency`, `FunctionGeneratorSetAmplitude`, `FunctionGeneratorSetOffset`, `FunctionGeneratorSetDutyCycle`, `FunctionGeneratorSetLoad`, `FunctionGeneratorOutputEnable`, `FunctionGeneratorSetBurstCount`, `FunctionGeneratorSetBurstState`, `FunctionGeneratorSetBurstTriggerSource`, `FunctionGeneratorReadFrequency`, `QueryIdentity`, `Reset`, `legacy::Reset`
- **`rigol.dp832`** — `DcPowerSupplySetVoltage`, `DcPowerSupplySetCurrentLimit`, `DcPowerSupplyOutputEnable`, `DcPowerSupplyOutputStateQuery`, `DcPowerSupplyOvpLevel`, `DcPowerSupplyOvpEnable`, `DcPowerSupplyOvpQuery`, `DcPowerSupplyReadVoltage`, `DcPowerSupplyReadCurrent`, `DcPowerSupplySetSenseMode`, `QueryIdentity`, `Reset`, `legacy::SetVoltage`, `legacy::ReadVoltage`, `legacy::OutputEnable`, `legacy::RemoteSense`, `legacy::Reset`
- **`rigol.ds1054z`** — `OscilloscopeSetTimebaseScale`, `OscilloscopeReadTimebaseScale`, `OscilloscopeSetChannelScale`, `OscilloscopeSetChannelDisplay`, `OscilloscopeSetChannelCoupling`, `OscilloscopeSetTriggerSource`, `OscilloscopeSetTriggerLevel`, `OscilloscopeSetTriggerSlope`, `OscilloscopeRun`, `OscilloscopeStop`, `OscilloscopeSingle`, `OscilloscopeMeasureVpp`, `OscilloscopeMeasureFrequency`, `OscilloscopeCaptureVoltageTrace`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::Reset`, `legacy::Shutdown`
- **`rigol.dsa815`** — `SpectrumAnalyzerSetCenterFrequency`, `SpectrumAnalyzerSetSpan`, `SpectrumAnalyzerSetRbw`, `SpectrumAnalyzerSetVbw`, `SpectrumAnalyzerSetRefLevel`, `SpectrumAnalyzerFetchTraceAscii`, `SpectrumAnalyzerMarkerPeak`, `SpectrumAnalyzerMarkerX`, `SpectrumAnalyzerMarkerY`, `SpectrumAnalyzerSweepContinuous`, `SpectrumAnalyzerSingleSweep`, `SpectrumAnalyzerWaitOpc`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::Reset`, `legacy::Shutdown`
- **`rigol.dsa832`** — `SpectrumAnalyzerSetCenterFrequency`, `SpectrumAnalyzerSetSpan`, `SpectrumAnalyzerSetRbw`, `SpectrumAnalyzerSetVbw`, `SpectrumAnalyzerSetRefLevel`, `SpectrumAnalyzerFetchTraceAscii`, `SpectrumAnalyzerMarkerPeak`, `SpectrumAnalyzerMarkerX`, `SpectrumAnalyzerMarkerY`, `SpectrumAnalyzerSweepContinuous`, `SpectrumAnalyzerSingleSweep`, `SpectrumAnalyzerWaitOpc`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::Reset`, `legacy::Shutdown`
- **`rigol.mso5074`** — `OscilloscopeSetTimebaseScale`, `OscilloscopeReadTimebaseScale`, `OscilloscopeSetChannelScale`, `OscilloscopeSetChannelDisplay`, `OscilloscopeSetChannelCoupling`, `OscilloscopeSetTriggerSource`, `OscilloscopeSetTriggerLevel`, `OscilloscopeSetTriggerSlope`, `OscilloscopeRun`, `OscilloscopeStop`, `OscilloscopeSingle`, `OscilloscopeMeasureVpp`, `OscilloscopeMeasureFrequency`, `OscilloscopeCaptureVoltageTrace`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::Reset`, `legacy::Shutdown`
- **`siglent.sdg2042x`** — `FunctionGeneratorSetWaveform`, `FunctionGeneratorSetFrequency`, `FunctionGeneratorSetAmplitude`, `FunctionGeneratorSetOffset`, `FunctionGeneratorSetDutyCycle`, `FunctionGeneratorSetLoad`, `FunctionGeneratorOutputEnable`, `FunctionGeneratorSetBurstCount`, `FunctionGeneratorSetBurstState`, `FunctionGeneratorSetBurstTriggerSource`, `FunctionGeneratorReadFrequency`, `QueryIdentity`, `Reset`, `legacy::Reset`
- **`siglent.sds1104x-e`** — `OscilloscopeSetTimebaseScale`, `OscilloscopeReadTimebaseScale`, `OscilloscopeSetChannelScale`, `OscilloscopeSetChannelDisplay`, `OscilloscopeSetChannelCoupling`, `OscilloscopeSetTriggerSource`, `OscilloscopeSetTriggerLevel`, `OscilloscopeSetTriggerSlope`, `OscilloscopeRun`, `OscilloscopeStop`, `OscilloscopeSingle`, `OscilloscopeMeasureVpp`, `OscilloscopeMeasureFrequency`, `OscilloscopeCaptureVoltageTrace`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::Reset`, `legacy::Shutdown`
- **`siglent.spd3303x`** — `DcPowerSupplySetVoltage`, `DcPowerSupplySetCurrentLimit`, `DcPowerSupplyOutputEnable`, `DcPowerSupplyOutputStateQuery`, `DcPowerSupplyOvpLevel`, `DcPowerSupplyOvpEnable`, `DcPowerSupplyOvpQuery`, `DcPowerSupplyReadVoltage`, `DcPowerSupplyReadCurrent`, `DcPowerSupplySetSenseMode`, `QueryIdentity`, `Reset`, `legacy::SetVoltage`, `legacy::ReadVoltage`, `legacy::OutputEnable`, `legacy::RemoteSense`, `legacy::Reset`
- **`siglent.ssa3021x`** — `SpectrumAnalyzerSetCenterFrequency`, `SpectrumAnalyzerSetSpan`, `SpectrumAnalyzerSetRbw`, `SpectrumAnalyzerSetVbw`, `SpectrumAnalyzerSetRefLevel`, `SpectrumAnalyzerFetchTraceAscii`, `SpectrumAnalyzerMarkerPeak`, `SpectrumAnalyzerMarkerX`, `SpectrumAnalyzerMarkerY`, `SpectrumAnalyzerSweepContinuous`, `SpectrumAnalyzerSingleSweep`, `SpectrumAnalyzerWaitOpc`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::Reset`, `legacy::Shutdown`
- **`tektronix.afg31000`** — `FunctionGeneratorSetWaveform`, `FunctionGeneratorSetFrequency`, `FunctionGeneratorSetAmplitude`, `FunctionGeneratorSetOffset`, `FunctionGeneratorSetDutyCycle`, `FunctionGeneratorSetLoad`, `FunctionGeneratorOutputEnable`, `FunctionGeneratorSetBurstCount`, `FunctionGeneratorSetBurstState`, `FunctionGeneratorSetBurstTriggerSource`, `FunctionGeneratorReadFrequency`, `QueryIdentity`, `Reset`, `legacy::Reset`
- **`tektronix.fca3100`** — `CounterMeasureFrequency`, `CounterMeasurePeriod`, `CounterSetGateTime`, `CounterSelectChannel`, `CounterResetTotalize`, `CounterReadTotalize`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::Reset`, `legacy::Shutdown`
- **`tektronix.mdo3024`** — `OscilloscopeSetTimebaseScale`, `OscilloscopeReadTimebaseScale`, `OscilloscopeSetChannelScale`, `OscilloscopeSetChannelDisplay`, `OscilloscopeSetChannelCoupling`, `OscilloscopeSetTriggerSource`, `OscilloscopeSetTriggerLevel`, `OscilloscopeSetTriggerSlope`, `OscilloscopeRun`, `OscilloscopeStop`, `OscilloscopeSingle`, `OscilloscopeMeasureVpp`, `OscilloscopeMeasureFrequency`, `OscilloscopeCaptureVoltageTrace`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::Reset`, `legacy::Shutdown`
- **`tektronix.rsa306b`** — `SpectrumAnalyzerSetCenterFrequency`, `SpectrumAnalyzerSetSpan`, `SpectrumAnalyzerSetRbw`, `SpectrumAnalyzerSetVbw`, `SpectrumAnalyzerSetRefLevel`, `SpectrumAnalyzerFetchTraceAscii`, `SpectrumAnalyzerMarkerPeak`, `SpectrumAnalyzerMarkerX`, `SpectrumAnalyzerMarkerY`, `SpectrumAnalyzerSweepContinuous`, `SpectrumAnalyzerSingleSweep`, `SpectrumAnalyzerWaitOpc`, `QueryIdentity`, `Reset`, `Shutdown`, `legacy::Reset`, `legacy::Shutdown`
