# Extended capability contracts — development revision 5

Audience: library consumers and independent device authors. These contracts describe development source and remain subject to conformance and distribution review. They do not claim a published version or hardware validation. Existing code is the baseline recorded by commit in the review manifest. Core owns typed interfaces, generated requests, host coordination and standard transports. Model command grammar, options, addresses and state policy stay in external device packages. No physical hardware validation is claimed.

## Common API and acquisition data

Append operations to the existing catalog, preserving C# enum ordinals. Generate Rust/C# synchronous and asynchronous request/view APIs from one manifest. `ChannelSelection` snapshots 1–1024 unique positive uint channels. Inclusive ascending ranges expand to explicit logical IDs before mapping; invalid/duplicate/unbound channels fail before any device traffic. No arbitrary wire fragments enter requests. Generic static SCPI profiles may render validated explicit selections but reject calibrated acquisitions, which require procedural engines.

`CalibratedWaveform` retains seconds and volts. Point samples have one strictly ascending trigger-relative time per value. A min/max envelope has one bin start per ordered pair and explicit positive bin duration; extrema have no invented within-bin times. `SpectrumTrace` retains nominal frequency anchors and dBm display amplitudes, start/stop, RBW, optional numeric VBW/filter state, reference and dB/div. Display peak-bin semantics, axis rounding and impedance provenance must be stated in result metadata/documentation. Arrays are owned, finite, bounded to one million entries and validated before exposure; C# snapshots provider buffers. No fabricated wall-clock origin or coherence claim.

Status clear, addressed device clear, reset/preset, measurement abort and interface clear are distinct operations. `AbortAndReset` requires a successful addressed stream clear followed by reset in one transaction; never reset after an uncertain clear. Acquisition-stop guarantees are model-specific: a clear may only establish the parser/output boundary, with stopped acquisition established by reset and its postconditions. The name does not imply that every instrument has a separate addressed abort command. Close releases resources and does not change outputs or relay state. No discovery/open operation probes, resets or actuates a device implicitly.

## Host transport and GPIB board coordination

Complete-message hosts advertise finite preallocation body budgets, EOI versus line framing, raw-message/status-byte and addressed-clear capabilities. New operations preflight their needed transport features before their first command. Existing scalar steps retain a 256-byte printable ASCII cap. Large trace and multiline responses have separate explicit bounded grammars; they cannot relax scalar validation. QueryBytes is exact EOI-delimited data, independent of SCPI binary-block syntax. A standard VISA GPIB connector disables character termination and reads one bounded EOI message, supporting embedded CR/LF and raw two-byte status. It is sync/worker, not falsely native async. Genuine native hosts retain the no-detached-access-on-cancel contract.

A shared coordinator is keyed by explicit provider namespace + actual resolved interface board, and separately by canonical primary/secondary device address. Alias/raw endpoint spellings never establish identity by guessing board zero. Applications share a coordinator across registries/connectors. One owned lease covers every step of a complete catalog operation, guard queries, decoding and cleanup. Same-board transactions cannot interleave; different boards can progress. Queued cancellation sends no command. Bus cancellation increments a generation, wakes queued requests and prevents any subsequent step of an old active transaction after its current native call drains. Ownership is retained until native I/O actually quiesces. A failed/ambiguous query poisons the physical device across handles/reopen; resynchronization must explicitly establish clean device output and parser boundary before removing quarantine.

`CancelBus` is cooperative host cancellation, not an IFC promise. Explicit `AbortBus` first cancels and waits for active I/O to drain within a supplied deadline, then calls a configured standard interface-clear handler while holding the board; unsupported handlers fail without bus mutation. Timeout leaves the active lease held until drained and does not run IFC concurrently with an unquiesced host call. A failed or expired drain/IFC sets the board failed state: both ordinary and addressed-recovery admission fail with SessionNeedsRecovery without device traffic. The transient abort fence is released, but the failed state remains. Explicit AbortBus can be retried; it again fences admission and drains actual active work before IFC. Only a successful, timely IFC retry restores board admission. Every individually quarantined device still requires successful addressed recovery; IFC does not remove device quarantine. IFC establishes controller/interface state and is not a substitute for device output recovery. VISA interface clear requires a system-controller GPIBn::INTFC session. The standard callback carries the complete provider/board key and registration rejects either mismatch before IFC. Generic unbound host callbacks are explicitly trusted to address the registered bus. VISA does not guarantee that VI_ATTR_TMO_VALUE preempts viGpibSendIFC (VPP-4.3 §6.5.3); its native pulse is at least100µs. The coordinator retains the fence until actual return, then checks the remaining budget; it promises neither native preemption nor a hard wall-clock completion bound. Device clear/SDC, DCL, IFC, *CLS and *RST must not be substituted. A worker caller cancelling its wait retains existing dispatched-work semantics; explicit bus cancellation is a separate API, checked between transfer steps. Queue, transaction and native-call timeouts are documented separately; no claim that dropping a VISA future terminates a native job.

Transaction completion is the success linearization point. Cancellation after a fully consumed response but before Complete returns Cancelled and withholds a successful result or persistent device-state commit; dropping the unfinished lease quarantines the device. A successful Complete precedes a later cancellation and is not retroactively revoked. The same rule applies to recovery: an SDC response alone cannot clear quarantine if its generation is cancelled before Complete. A deterministic raw-lease test consumes the response, synchronously calls CancelBus, then asserts Complete refusal, quarantine, unaffected-address progress and explicit addressed recovery.

Minimum deterministic tests: same-board/different-board; cancel before gate/during call/after response; queued old versus new generation; abort unsupported/failure/timeout; late responses; physical alias quarantine; concurrent close; required cap rejection before traffic; safe unaffected-board/device progress and explicit recovery.

## Validation and delivery

The review matrix links every requested feature and selected adjacency to primary sections, generated API and independent tests. Test exact command bytes plus boundary options, malformed/short/oversized data, count/unit drift, device error/status, no-I/O local rejection, fault quarantine, alias registration, state reset, async cancellation and worker behavior. Use deterministic native hosts and bounded EOI fakes, not hardware. Build SDK source and local development feeds, then each external package and untouched vendor compatibility consumers. Run generated-output drift checks and independent fixture assertions. Required release-readiness evidence: source and packed Rust/.NET consumers on Linux/Windows x64 and .NET8/10 Native AOT; record exact commits/artifact/CIrun IDs. Cross-compile or old CI is not execution evidence. No immutable released package is overwritten; use a new development version for changed contracts. Implementation review must inspect all ten areas under rubricv2, and cannot infer passing functionality from this design.

## Procedural execution and capability admission

The procedural engine freezes each bounded plan before dispatch. Every child of a conditional is preflighted even when skipped. Predicates select only statically authored steps; native text never becomes an arbitrary command. Complete, fully consumed read-only guard refusals can return InvalidArgument/UnsupportedOperation without quarantine. Writes, addressed clear and explicitly marked mutating queries make subsequent refusal uncertain and require recovery. MEAS? and read-and-reset operations are mutating queries even though they return data. Malformed, incomplete, oversized, late or host-failed responses always require explicit recovery.

ExclusiveSession means the host owns one unique physical session and serializes whole operations, not merely individual writes. It is an explicit connector assertion. Coordinated connectors enforce one physical address per provider/board across endpoint aliases, hold active ownership until native calls drain, and require the matching top operation context for I/O. Rust native clients restore context on every poll with `in_context`; they must not hold a thread-local guard across await. The .NET context uses a chained AsyncLocal identity. Re-entry through a held ancestor board fails before waiting. Raw clients activate their lease context explicitly.

A quiescent close failure retires the wrapper once, releases its alias reservation, and poisons the physical device. Reopen requires addressed recovery before ordinary I/O. Native close is not silently retried. An attempted close during active I/O is rejected without retiring the wrapper. Borrowed close retires the wrapper/reservation while leaving its host-owned resource open. These are resource and stream guarantees, not output shutdown.

The EOI/VISA host message deadline is finite and configurable up to3600 s, allowing long integrations; operation-specific status polls retain their own≤600 s limits. The EOI adapter has strict LF+END text framing by default and an explicit END-only ASCII text policy. Raw reads preserve all bytes, including CR/LF, and never strip binary blocks. Byte budgets are checked before arithmetic/allocation. The VISA GPIB connector verifies resolved INSTR identity, retains its resource-manager lifetime, disables character termination, and uses native END status. The optional IFC callback admits only a matching INTFC system-controller session. Blocking VISA supplies sync/worker execution. An application must share its coordinator; the library cannot serialize independent native processes or front-panel operators.

`AmplitudeReading` carries the programmed value and actual selected unit. Vpp/Vrms results must be positive; dBm may be signed. ProgramAmplitude returns the observed value in the requested unit within caller-supplied maximum error. ProgramClockFrequency similarly returns observed Hz within a caller-supplied tolerance. SetClockFrequency returns the observed frequency, which may be quantized by a device. Neither contract equates setting readback with measured output accuracy.

## Appended operation reference

The manifest is the canonical input for matching Rust/C# requests, sync/native views, operation metadata and installed generator tooling. The entries below contain no device command grammar. Device packages select and qualify a subset. Existing scalar and binary operations retain their positions; the following operations extend the development API.

| Operation | Arguments | Reply / unit |
|---|---|---|
| `ClearStatus` | none | unit / Unknown |
| `DeviceClear` | none | unit / Unknown |
| `Abort` | none | unit / Unknown |
| `DmmConfigureVoltageDcIntegration` | `range` (optional_number), `nplc` (number) | unit / Unknown |
| `DmmConfigureVoltageAcBandwidth` | `range` (optional_number), `minimum_bandwidth_hz` (number) | unit / Unknown |
| `DmmArmImmediate` | `continuous` (boolean) | unit / Unknown |
| `DmmReadNplc` | none | quantity / PowerLineCycle |
| `DmmReadAcBandwidth` | none | quantity / Hertz |
| `FunctionGeneratorSetAmplitudeUnit` | `amplitude_unit` (amplitude_unit) | unit / Unknown |
| `FunctionGeneratorProgramAmplitude` | `value` (number), `amplitude_unit` (amplitude_unit), `maximum_error` (number) | amplitude / Unknown |
| `FunctionGeneratorSetPulseWidth` | `seconds` (number) | unit / Unknown |
| `FunctionGeneratorSetPulseTransition` | `seconds` (number) | unit / Unknown |
| `FunctionGeneratorSetRampSymmetry` | `percent` (number) | unit / Unknown |
| `FunctionGeneratorSetSyncOutput` | `enabled` (boolean) | unit / Unknown |
| `FunctionGeneratorSetOutputInverted` | `inverted` (boolean) | unit / Unknown |
| `FunctionGeneratorReadOffset` | none | quantity / Volt |
| `FunctionGeneratorReadPulseWidth` | none | quantity / Second |
| `FunctionGeneratorReadRampSymmetry` | none | quantity / Percent |
| `CounterConfigureInput` | `channel` (channel), `level_volts` (number), `slope` (edge_slope), `coupling` (signal_coupling), `low_pass_enabled` (boolean), `attenuation` (number) | unit / Unknown |
| `CounterMeasureTimeInterval` | `start_channel` (channel), `stop_channel` (channel) | quantity / Second |
| `SwitchCloseChannels` | `channels` (channel_selection) | unit / Unknown |
| `SwitchOpenChannels` | `channels` (channel_selection) | unit / Unknown |
| `SwitchChannelsAreClosed` | `channels` (channel_selection) | boolean / Unknown |
| `DigitalIoSetClockFrequency` | `module` (channel), `hz` (number) | quantity / Hertz |
| `DigitalIoReadClockFrequency` | `module` (channel) | quantity / Hertz |
| `DigitalIoSetClockLevel` | `module` (channel), `volts` (number) | unit / Unknown |
| `DigitalIoReadClockLevel` | `module` (channel) | quantity / Volt |
| `DigitalIoSetClockEnabled` | `module` (channel), `enabled` (boolean) | unit / Unknown |
| `DigitalIoReadClockEnabled` | `module` (channel) | boolean / Unknown |
| `OscilloscopeSetAcquisitionMode` | `mode` (acquisition_mode) | unit / Unknown |
| `OscilloscopeSetAverageCount` | `count` (count) | unit / Unknown |
| `OscilloscopeSetTriggerCoupling` | `coupling` (trigger_coupling) | unit / Unknown |
| `OscilloscopeSetChannelPosition` | `channel` (channel), `divisions` (number) | unit / Unknown |
| `OscilloscopeSetChannelBandwidthLimit` | `channel` (channel), `enabled` (boolean) | unit / Unknown |
| `OscilloscopeSetChannelInverted` | `channel` (channel), `inverted` (boolean) | unit / Unknown |
| `OscilloscopeAutoset` | `settle_seconds` (number) | unit / Unknown |
| `OscilloscopeWaitSingle` | none | unit / Unknown |
| `OscilloscopeCaptureWaveform` | `channel` (channel) | calibrated_waveform / Volt |
| `SpectrumAnalyzerSetStartFrequency` | `hz` (number) | unit / Unknown |
| `SpectrumAnalyzerSetStopFrequency` | `hz` (number) | unit / Unknown |
| `SpectrumAnalyzerSetInputImpedance` | `ohms` (number) | unit / Unknown |
| `SpectrumAnalyzerSetVerticalScale` | `db_per_division` (number) | unit / Unknown |
| `SpectrumAnalyzerSetSweepTime` | `seconds` (number) | unit / Unknown |
| `SpectrumAnalyzerSetVideoFilter` | `enabled` (boolean) | unit / Unknown |
| `SpectrumAnalyzerSetInputRange` | `range` (count) | unit / Unknown |
| `SpectrumAnalyzerSetTrackingOffset` | `hz` (number) | unit / Unknown |
| `SpectrumAnalyzerSetTrackingOffsetEnabled` | `enabled` (boolean) | unit / Unknown |
| `SpectrumAnalyzerFetchTrace` | none | spectrum_trace / Dbm |
| `AbortAndReset` | none | unit / Unknown |
| `FunctionGeneratorReadAmplitude` | none | amplitude / Unknown |
| `FunctionGeneratorSetPulseDutyCycle` | `percent` (number) | unit / Unknown |
| `FunctionGeneratorSetPulseHold` | `mode` (pulse_hold_mode) | unit / Unknown |
| `CounterMeasureFrequencyChannel` | `channel` (channel), `gate_seconds` (number) | quantity / Hertz |
| `CounterMeasurePeriodChannel` | `channel` (channel), `gate_seconds` (number) | quantity / Second |
| `CounterMeasurePulseWidthChannel` | `channel` (channel), `gate_seconds` (number) | quantity / Second |
| `CounterMeasureDutyCycleChannel` | `channel` (channel), `gate_seconds` (number) | quantity / Percent |
| `CounterReadTotalizeChannel` | `channel` (channel), `reset_after` (boolean) | count / Count |
| `CounterSetInputThreshold` | `channel` (channel), `volts` (number) | unit / Unknown |
| `SpectrumAnalyzerSetFrequencyRange` | `start_hz` (number), `stop_hz` (number) | unit / Unknown |
| `SpectrumAnalyzerManualPoint` | `hz` (number) | unit / Unknown |
| `SpectrumAnalyzerClearTrace` | none | unit / Unknown |
| `SpectrumAnalyzerClearDisplay` | none | unit / Unknown |
| `OscilloscopeReadChannelPosition` | `channel` (channel) | quantity / Division |
| `OscilloscopeSetTriggerMode` | `mode` (trigger_mode) | unit / Unknown |
| `DigitalIoProgramClockFrequency` | `module` (channel), `hz` (number), `maximum_error` (number) | quantity / Hertz |

Primary transport reference: [IVI VPP-4.3 VISA Library Specification (2024-01-04)](https://www.ivifoundation.org/downloads/VISA/vpp43_2024-01-04.pdf), INSTR §5.2, GPIB INTFC §5.3.4, viRead completion statuses, viClear (addressed clear), viGpibSendIFC (interface clear), VI_ATTR_RSRC_CLASS/INTF_TYPE/INTF_NUM/GPIB_PRIMARY_ADDR/GPIB_SECONDARY_ADDR and system-controller attributes. Native END and maximum-count are distinct outcomes; no SCPI operation is substituted for these transport actions.

Address admission deliberately restricts primary and secondary addresses to0–30 (or no secondary). VISA can represent a secondary value31, which this SDK currently excludes rather than aliases to no-secondary. The IVI opener must supply a fresh, uniquely owned GPIB INSTR session with native END reception enabled (default unsuppressed END). The connector disables termination-character completion and enables send-END; the typed IVI abstraction does not expose a portable suppression toggle. Native Rust VISA explicitly clears SUPPRESS_END_EN. A host returning nondefault suppressed-END sessions violates the connector contract and may reach the bounded timeout; it cannot establish a successful complete response.

The neutral Rust SDK/core/facade minimum remains1.85. The optional VISA provider and full VISA-enabled workspace require1.93: `visa-rs=0.7.1` uses `visa-sys0.2.0`, whose corrected fixed-width ViUInt32/ViInt32 bindings avoid LP64 width mismatches in the older alpha dependency. Source and packed provider proofs resolve this same pinned binding; the private fixture has abort-on-call symbols for SDK-unused VISA APIs solely to satisfy MSVC object linking. Those stubs do not simulate supported behavior.

## Follow-up API and recovery clarification

The neutral catalog also includes `OscilloscopeSetTriggerHoldoff(seconds)` (positive finite seconds) and `OscilloscopeReadTriggerHoldoff` (Second quantity). Device packages qualify their own ranges and protocol. Static profiles cannot implement `DeviceClear` or `AbortAndReset`: a text write such as `*CLS` cannot perform addressed clear. Those IDs are rejected by profile construction in both languages, by the installed profile schema and generator validation. Procedural backends must use the actual addressed-clear step under the recovery lease.

The profile schema retains a curated static-operation allowlist and now includes bounded channel-selection operations and physical Percent, PowerLineCycle and Division declarations at flat and choice sites. Measured Count replies, owned WaitSingle/infinite Arm state and specialized calibrated/acquisition reply shapes require procedural backends; text profiles cannot fabricate these results. Shared procedural recovery also requires an unconditional first addressed-clear step, never a skipped predicate or a preceding text write. A static `SwitchChannelsAreClosed` plan requires an instrument-produced aggregate Boolean; a native per-channel CSV reply is not implicitly folded.

Shared-board serialization and explicit Vpp/Vrms/dBm types were already present before this follow-up. New mixed-registry sync/native/worker tests demonstrate coordinator sharing and different-board progress. The coordinator is process-local and must be shared by host composition; it does not arbitrate another process or a front panel. New 33210/33220 select-then-program Vrms cases exercise persistent unit selection, observed amplitude/tolerance and preserved offset.

## Owned single-acquisition control

- `OscilloscopePollSingle` returns boolean. One bounded status exchange on the owned single acquisition. A false reply leaves the acquisition pending. Only a validated true permits a fetch.
- `OscilloscopeAbortAcquisition` returns unit. Stop the owned pending single acquisition. Verify stop and invalidate the pending epoch before returning success. Do not authorize a fetch.

Both operations are optional, procedural and parameterless. Their advertised support
must describe a driver that retains ownership across calls. Static profiles cannot
supply the required evidence. An unknown descriptor or a host declaration alone
cannot authorize the bounded workflow. Inspect both operations, then require the
effective opened set including Single and CaptureWaveform before programming or
arming. Existing blocking recipes still require WaitSingle and do not opt into polling.

A status exchange must be short, release the board on return, and leave the same
acquisition reserved while pending. Only a fresh, matching single sequence with
verified count, event state, configuration and capture geometry can return true.
An idle or stopped state alone cannot prove this. The driver must verify a stop
and invalidate the acquisition before acknowledging AbortAcquisition. Any ambiguity,
malformed reply, wire timeout or lost acknowledgement is a fault. Neither operation
is a generic device clear. A cancelled or late reply cannot retire the reservation
or authorize a capture. Re-arm explicitly for each new acquisition.

### Timing of the owned bounded workflow

The poll window starts when the workflow accepts Single. The first poll must
start before both the window and the workflow deadline. A validated reply at
the window edge is timely only while the outer budget remains. After a pending
reply the host waits one interval, capped by the remaining window. Another
exchange requires at least one full interval left in both the poll window
and the workflow budget at admission, including time spent queued or
obtaining the catalog capability. The host waits out a short tail off the bus.

The last accepted pending reply can precede the end of the window by nearly
two intervals, or longer if scheduling or admission is delayed. With a 20 ms
window and 10 ms interval, a pending reply at 1 ms leaves only 9 ms when the
host wakes at 11 ms. Even if the scope is ready by then, the host skips the
next poll and requests stop at 20 ms. `PendingAborted` establishes the last
observed status and verified stop. A trigger could have arrived between them.
Never infer a missed trigger or a DUT verdict from this result alone.

Allow at least the required response time plus two intervals for polling,
with additional margin for status exchanges, queuing and scheduling. The
workflow timeout must also cover arming and the complete stop verification
or fetch. The effective window ends at the earlier of the requested end
and the workflow deadline. If they coincide or the workflow expires first,
a still-pending acquisition has no time left for verified stop. The workflow
reports `Deadline` and quarantines the client without stopping or fetching.

Only an accepted pending reply and proof that no later poll reached the
provider permit the verified stop path. An admission deadline may therefore
leave an undispatched attempt in a successful report. Cancellation observed
before poll dispatch leaves the acquisition pending and the client quarantined.
If cancellation coincides with expiry at admission, the receipt still proves
expiry before dispatch and records caller cancellation. Cancellation prevents
the subsequent stop. Synchronous polling observes both the ambient invocation
and the explicit cancellation token. Pass cancellation explicitly for native
async and worker workflows.

A late result from any started exchange, even a pending result, is a fault.
The workflow never interprets a transport timeout as pending. The outer
budget and cancellation continue to apply while waiting, stopping and
fetching. The host cannot
interrupt admitted provider work or prove when an electrical trigger occurred.

### Manual applicability and qualification boundary

The reviewed example is the two-channel TDS1002 with the commissioned TDS2CMA.
Identify the exact model and module using the [Tektronix user manual 071-1064-00](https://download.tek.com/manual/071106400.pdf)
(PDF pages 20 and 145, SHA-256 `4367b631e30b285bf3810b65df3bbf4a484ec8ebf9b1cbade60a7f03441a66f3`).
The [programmer manual 071-1075-04](https://download.tek.com/manual/071107504.pdf)
(SHA-256 `659af48133a18ed9e0d5c3d16d5657a291edb15b3f71f69848473e9496d9d028`)
distinguishes sequence completion from stop on printed pages 2-47 through 2-51
(PDF 67–71). Pages 2-57 through 2-58, 2-170 and 3-13 (PDF 77–78, 190 and 299)
describe status and demonstrate single-sequence polling. Reproduce these checks
after verifying each digest, for example with `pdftotext -layout -f 299 -l 299 071107504.pdf -`.
No device command, pulse trigger mode or physical capability is enabled here.
Require separate driver qualification on the exact firmware, module, probe and
controller, including the race between the last pending response and stop.

## Optional pulse-width trigger configuration

`OscilloscopeConfigurePulseWidthTrigger` programs a pulse-width trigger in Normal
mode and verifies the effective settings under one procedural lease. The ordered
arguments in Rust and C# are

| Argument | Type | Meaning |
|---|---|---|
| `source` | `PulseTriggerSource` | Channel1, Channel2, External or External5 |
| `polarity` | `PulsePolarity` | Positive or Negative |
| `condition` | `PulseWidthCondition` | LongerThan, ShorterThan, Equal or NotEqual |
| `width_seconds` | number | Positive finite comparison threshold in seconds |
| `level_volts` | number | Signed finite trigger level at the selected source in volts |
| `maximum_error_seconds` | number | Finite nonnegative absolute error allowed on width readback |

The operation returns the observed threshold as a Valid Second quantity. It
must be finite, positive and within the inclusive absolute error of the request.
Zero error requires exact equality. Compare the absolute difference of the
binary64 values without rounding or an extra epsilon. A nominal decimal
boundary can fall outside the tolerance after conversion to binary64.
The error allowance applies only to the
setting readback. It never defines an equality band or changes the predicate.
The returned value establishes neither a measured pulse length nor a trigger.

A provider must reject unsupported combinations, ranges and unqualified
comparison semantics before sending commands. It must check the applicable
source, level, probe and scale constraints, verify trigger type, Normal mode,
source, polarity, condition, level, width and device status before success,
and retain the verified settings for freshness checks on arm and capture.
Never silently select EDGE. A failed or uncertain mutation requires recovery.
Static profiles cannot establish this contract. The SDK checks request and
reply shape and width bounds. Device-specific evidence remains the driver's
responsibility.

For an owned sequence inspect the effective opened capabilities and reserve
this operation together with Single, CaptureWaveform and either WaitSingle
or both PollSingle and AbortAcquisition. Unknown support cannot authorize the
sequence. Configure on the clean reservation before Single. Configuration
neither arms nor completes a capture. Keep the same owner until capture or
verified stop. Reconfiguration is forbidden while pending or complete.
Existing EDGE operations and capture recipes retain their requirements.

For the TDS1002 and TDS2CMA identified above, see programmer manual
071-1075-04 printed pages 2-229 through 2-234 (PDF 249–254). The source
choices are CH1, CH2, EXT and EXT5. OUTside selects longer pulses and INside
selects shorter ones. The model's inclusive 33 ns to 10 s range and width
quantization belong in its driver. Do not assume an equality band or an
alternate comparison spelling. Verify the hashes above and extract with
`pdftotext -layout -f 249 -l 254 071107504.pdf -`.
Separate driver and bench qualification must demonstrate selection of headers
above 10 ms over 1–2 ms data bits in a 50 ms record. No model is enabled here.
