#nullable enable
using Ivi.Visa;
// Static IVI8.0.2 test double; no reflection is used by the executable.
internal sealed unsafe partial class FakeGpib : IGpibSession, IGpibInterfaceSession, IMessageBasedRawIO {
Ivi.Visa.GpibAddressedState Ivi.Visa.IGpibInterfaceSession.AddressState { get => throw new System.NotSupportedException("AddressState"); }
System.Boolean Ivi.Visa.IGpibInterfaceSession.AllowDma { get => throw new System.NotSupportedException("AllowDma"); set { throw new System.NotSupportedException("AllowDma"); } }
Ivi.Visa.LineState Ivi.Visa.IGpibInterfaceSession.AtnState { get => throw new System.NotSupportedException("AtnState"); }
System.Int16 Ivi.Visa.IGpibInterfaceSession.HS488CableLength { get => throw new System.NotSupportedException("HS488CableLength"); set { throw new System.NotSupportedException("HS488CableLength"); } }
System.Byte Ivi.Visa.IGpibInterfaceSession.DeviceStatusByte { get => throw new System.NotSupportedException("DeviceStatusByte"); set { throw new System.NotSupportedException("DeviceStatusByte"); } }
Ivi.Visa.IOProtocol Ivi.Visa.IGpibInterfaceSession.IOProtocol { get => throw new System.NotSupportedException("IOProtocol"); set { throw new System.NotSupportedException("IOProtocol"); } }
System.Boolean Ivi.Visa.IGpibInterfaceSession.IsControllerInCharge { get => throw new System.NotSupportedException("IsControllerInCharge"); }
System.Boolean Ivi.Visa.IGpibInterfaceSession.IsSystemController { get => SystemController; set { throw new System.NotSupportedException("IsSystemController"); } }
Ivi.Visa.LineState Ivi.Visa.IGpibInterfaceSession.NdacState { get => throw new System.NotSupportedException("NdacState"); }
System.Int16 Ivi.Visa.IGpibInterfaceSession.PrimaryAddress { get => Primary; set { throw new System.NotSupportedException("PrimaryAddress"); } }
Ivi.Visa.LineState Ivi.Visa.IGpibInterfaceSession.RenState { get => throw new System.NotSupportedException("RenState"); }
System.Int16 Ivi.Visa.IGpibInterfaceSession.SecondaryAddress { get => Secondary; set { throw new System.NotSupportedException("SecondaryAddress"); } }
System.Boolean Ivi.Visa.IGpibInterfaceSession.SendEndEnabled { get => throw new System.NotSupportedException("SendEndEnabled"); set { SendEnd=value; } }
Ivi.Visa.LineState Ivi.Visa.IGpibInterfaceSession.SrqState { get => throw new System.NotSupportedException("SrqState"); }
System.Byte Ivi.Visa.IGpibInterfaceSession.TerminationCharacter { get => throw new System.NotSupportedException("TerminationCharacter"); set { throw new System.NotSupportedException("TerminationCharacter"); } }
System.Boolean Ivi.Visa.IGpibInterfaceSession.TerminationCharacterEnabled { get => throw new System.NotSupportedException("TerminationCharacterEnabled"); set { Termination=value; } }
Ivi.Visa.IMessageBasedRawIO Ivi.Visa.IGpibInterfaceSession.RawIO { get => this; }
void Ivi.Visa.IGpibInterfaceSession.AssertTrigger() { throw new System.NotSupportedException("AssertTrigger"); }
void Ivi.Visa.IGpibInterfaceSession.PassControl(System.Int16 primaryAddress) { throw new System.NotSupportedException("PassControl"); }
void Ivi.Visa.IGpibInterfaceSession.PassControl(System.Int16 primaryAddress,System.Int16 secondaryAddress) { throw new System.NotSupportedException("PassControl"); }
void Ivi.Visa.IGpibInterfaceSession.ControlAtn(Ivi.Visa.AtnMode command) { throw new System.NotSupportedException("ControlAtn"); }
System.Int32 Ivi.Visa.IGpibInterfaceSession.SendCommand(System.Byte[] data) { throw new System.NotSupportedException("SendCommand"); }
void Ivi.Visa.IGpibInterfaceSession.SendRemoteLocalCommand(Ivi.Visa.GpibInterfaceRemoteLocalMode mode) { throw new System.NotSupportedException("SendRemoteLocalCommand"); }
void Ivi.Visa.IGpibInterfaceSession.SendInterfaceClear() { Ifcs++;if(FailIfc)throw new System.IO.IOException("IFC"); }
event System.EventHandler<Ivi.Visa.VisaEventArgs> Ivi.Visa.IGpibInterfaceSession.Cleared { add { throw new System.NotSupportedException(); } remove { throw new System.NotSupportedException(); } }
event System.EventHandler<Ivi.Visa.GpibControllerInChargeEventArgs> Ivi.Visa.IGpibInterfaceSession.ControllerInCharge { add { throw new System.NotSupportedException(); } remove { throw new System.NotSupportedException(); } }
event System.EventHandler<Ivi.Visa.VisaEventArgs> Ivi.Visa.IGpibInterfaceSession.Listen { add { throw new System.NotSupportedException(); } remove { throw new System.NotSupportedException(); } }
event System.EventHandler<Ivi.Visa.VisaEventArgs> Ivi.Visa.IGpibInterfaceSession.ServiceRequest { add { throw new System.NotSupportedException(); } remove { throw new System.NotSupportedException(); } }
event System.EventHandler<Ivi.Visa.VisaEventArgs> Ivi.Visa.IGpibInterfaceSession.Talk { add { throw new System.NotSupportedException(); } remove { throw new System.NotSupportedException(); } }
event System.EventHandler<Ivi.Visa.VisaEventArgs> Ivi.Visa.IGpibInterfaceSession.Trigger { add { throw new System.NotSupportedException(); } remove { throw new System.NotSupportedException(); } }
System.Boolean Ivi.Visa.IGpibSession.AllowDma { get => throw new System.NotSupportedException("AllowDma"); set { throw new System.NotSupportedException("AllowDma"); } }
System.Int16 Ivi.Visa.IGpibSession.PrimaryAddress { get => Primary; }
System.Boolean Ivi.Visa.IGpibSession.ReaddressingEnabled { get => throw new System.NotSupportedException("ReaddressingEnabled"); set { throw new System.NotSupportedException("ReaddressingEnabled"); } }
Ivi.Visa.LineState Ivi.Visa.IGpibSession.RenState { get => throw new System.NotSupportedException("RenState"); }
System.Int16 Ivi.Visa.IGpibSession.SecondaryAddress { get => Secondary; }
System.Boolean Ivi.Visa.IGpibSession.UnaddressingEnabled { get => throw new System.NotSupportedException("UnaddressingEnabled"); set { throw new System.NotSupportedException("UnaddressingEnabled"); } }
void Ivi.Visa.IGpibSession.SendRemoteLocalCommand(Ivi.Visa.RemoteLocalMode mode) { throw new System.NotSupportedException("SendRemoteLocalCommand"); }
void Ivi.Visa.IGpibSession.SendRemoteLocalCommand(Ivi.Visa.GpibInstrumentRemoteLocalMode mode) { throw new System.NotSupportedException("SendRemoteLocalCommand"); }
System.Byte[] Ivi.Visa.IMessageBasedRawIO.Read() { throw new System.NotSupportedException("Read"); }
System.Byte[] Ivi.Visa.IMessageBasedRawIO.Read(System.Int64 count) { throw new System.NotSupportedException("Read"); }
System.Byte[] Ivi.Visa.IMessageBasedRawIO.Read(System.Int64 count,out Ivi.Visa.ReadStatus readStatus) { var frame=Frames.Dequeue();readStatus=frame.Status;return frame.Bytes; }
void Ivi.Visa.IMessageBasedRawIO.Read(System.Byte[] buffer,System.Int64 index,System.Int64 count,out System.Int64 actualCount,out Ivi.Visa.ReadStatus readStatus) { throw new System.NotSupportedException("Read"); }
void Ivi.Visa.IMessageBasedRawIO.Read(System.Byte* buffer,System.Int64 index,System.Int64 count,out System.Int64 actualCount,out Ivi.Visa.ReadStatus readStatus) { throw new System.NotSupportedException("Read"); }
Ivi.Visa.IVisaReadResult Ivi.Visa.IMessageBasedRawIO.Read(System.Span<System.Byte> buffer) { throw new System.NotSupportedException("Read"); }
System.String Ivi.Visa.IMessageBasedRawIO.ReadString() { throw new System.NotSupportedException("ReadString"); }
System.String Ivi.Visa.IMessageBasedRawIO.ReadString(System.Int64 count) { throw new System.NotSupportedException("ReadString"); }
System.String Ivi.Visa.IMessageBasedRawIO.ReadString(System.Int64 count,out Ivi.Visa.ReadStatus readStatus) { throw new System.NotSupportedException("ReadString"); }
void Ivi.Visa.IMessageBasedRawIO.Write(System.Byte[] buffer) { Writes.Add(buffer); }
void Ivi.Visa.IMessageBasedRawIO.Write(System.Byte[] buffer,System.Int64 index,System.Int64 count) { throw new System.NotSupportedException("Write"); }
void Ivi.Visa.IMessageBasedRawIO.Write(System.Byte* buffer,System.Int64 index,System.Int64 count) { throw new System.NotSupportedException("Write"); }
void Ivi.Visa.IMessageBasedRawIO.Write(System.ReadOnlySpan<System.Byte> buffer) { throw new System.NotSupportedException("Write"); }
void Ivi.Visa.IMessageBasedRawIO.Write(System.String buffer) { throw new System.NotSupportedException("Write"); }
void Ivi.Visa.IMessageBasedRawIO.Write(System.String buffer,System.Int64 index,System.Int64 count) { throw new System.NotSupportedException("Write"); }
Ivi.Visa.IVisaAsyncResult Ivi.Visa.IMessageBasedRawIO.BeginWrite(System.String buffer) { throw new System.NotSupportedException("BeginWrite"); }
Ivi.Visa.IVisaAsyncResult Ivi.Visa.IMessageBasedRawIO.BeginWrite(System.String buffer,System.Object state) { throw new System.NotSupportedException("BeginWrite"); }
Ivi.Visa.IVisaAsyncResult Ivi.Visa.IMessageBasedRawIO.BeginWrite(System.String buffer,Ivi.Visa.VisaAsyncCallback callback,System.Object state) { throw new System.NotSupportedException("BeginWrite"); }
Ivi.Visa.IVisaAsyncResult Ivi.Visa.IMessageBasedRawIO.BeginWrite(System.Byte[] buffer) { throw new System.NotSupportedException("BeginWrite"); }
Ivi.Visa.IVisaAsyncResult Ivi.Visa.IMessageBasedRawIO.BeginWrite(System.Byte[] buffer,System.Object state) { throw new System.NotSupportedException("BeginWrite"); }
Ivi.Visa.IVisaAsyncResult Ivi.Visa.IMessageBasedRawIO.BeginWrite(System.Byte[] buffer,System.Int64 index,System.Int64 count) { throw new System.NotSupportedException("BeginWrite"); }
Ivi.Visa.IVisaAsyncResult Ivi.Visa.IMessageBasedRawIO.BeginWrite(System.Byte[] buffer,System.Int64 index,System.Int64 count,System.Object state) { throw new System.NotSupportedException("BeginWrite"); }
Ivi.Visa.IVisaAsyncResult Ivi.Visa.IMessageBasedRawIO.BeginWrite(System.Byte[] buffer,Ivi.Visa.VisaAsyncCallback callback,System.Object state) { throw new System.NotSupportedException("BeginWrite"); }
Ivi.Visa.IVisaAsyncResult Ivi.Visa.IMessageBasedRawIO.BeginWrite(System.Byte[] buffer,System.Int64 index,System.Int64 count,Ivi.Visa.VisaAsyncCallback callback,System.Object state) { throw new System.NotSupportedException("BeginWrite"); }
System.Int64 Ivi.Visa.IMessageBasedRawIO.EndWrite(Ivi.Visa.IVisaAsyncResult result) { throw new System.NotSupportedException("EndWrite"); }
Ivi.Visa.IVisaAsyncResult Ivi.Visa.IMessageBasedRawIO.BeginRead(System.Int32 count) { throw new System.NotSupportedException("BeginRead"); }
Ivi.Visa.IVisaAsyncResult Ivi.Visa.IMessageBasedRawIO.BeginRead(System.Int32 count,System.Object state) { throw new System.NotSupportedException("BeginRead"); }
Ivi.Visa.IVisaAsyncResult Ivi.Visa.IMessageBasedRawIO.BeginRead(System.Int32 count,Ivi.Visa.VisaAsyncCallback callback,System.Object state) { throw new System.NotSupportedException("BeginRead"); }
Ivi.Visa.IVisaAsyncResult Ivi.Visa.IMessageBasedRawIO.BeginRead(System.Byte[] buffer) { throw new System.NotSupportedException("BeginRead"); }
Ivi.Visa.IVisaAsyncResult Ivi.Visa.IMessageBasedRawIO.BeginRead(System.Byte[] buffer,System.Object state) { throw new System.NotSupportedException("BeginRead"); }
Ivi.Visa.IVisaAsyncResult Ivi.Visa.IMessageBasedRawIO.BeginRead(System.Byte[] buffer,System.Int64 index,System.Int64 count) { throw new System.NotSupportedException("BeginRead"); }
Ivi.Visa.IVisaAsyncResult Ivi.Visa.IMessageBasedRawIO.BeginRead(System.Byte[] buffer,System.Int64 index,System.Int64 count,System.Object state) { throw new System.NotSupportedException("BeginRead"); }
Ivi.Visa.IVisaAsyncResult Ivi.Visa.IMessageBasedRawIO.BeginRead(System.Byte[] buffer,Ivi.Visa.VisaAsyncCallback callback,System.Object state) { throw new System.NotSupportedException("BeginRead"); }
Ivi.Visa.IVisaAsyncResult Ivi.Visa.IMessageBasedRawIO.BeginRead(System.Byte[] buffer,System.Int64 index,System.Int64 count,Ivi.Visa.VisaAsyncCallback callback,System.Object state) { throw new System.NotSupportedException("BeginRead"); }
System.Int64 Ivi.Visa.IMessageBasedRawIO.EndRead(Ivi.Visa.IVisaAsyncResult result) { throw new System.NotSupportedException("EndRead"); }
System.String Ivi.Visa.IMessageBasedRawIO.EndReadString(Ivi.Visa.IVisaAsyncResult result) { throw new System.NotSupportedException("EndReadString"); }
void Ivi.Visa.IMessageBasedRawIO.AbortAsyncOperation(Ivi.Visa.IVisaAsyncResult result) { throw new System.NotSupportedException("AbortAsyncOperation"); }
System.Threading.Tasks.Task<Ivi.Visa.IVisaReadResult> Ivi.Visa.IMessageBasedRawIO.ReadAsync(System.Memory<System.Byte> buffer,System.Threading.CancellationToken token) { throw new System.NotSupportedException("ReadAsync"); }
System.Threading.Tasks.Task<Ivi.Visa.IVisaReadResult> Ivi.Visa.IMessageBasedRawIO.ReadAsync(System.Byte[] buffer,System.Int64 index,System.Int64 count,System.Threading.CancellationToken token) { throw new System.NotSupportedException("ReadAsync"); }
System.Threading.Tasks.Task Ivi.Visa.IMessageBasedRawIO.WriteAsync(System.ReadOnlyMemory<System.Byte> buffer,System.Threading.CancellationToken token) { throw new System.NotSupportedException("WriteAsync"); }
System.Threading.Tasks.Task Ivi.Visa.IMessageBasedRawIO.WriteAsync(System.Byte[] buffer,System.Int64 index,System.Int32 count,System.Threading.CancellationToken token) { throw new System.NotSupportedException("WriteAsync"); }
Ivi.Visa.IOProtocol Ivi.Visa.IMessageBasedSession.IOProtocol { get => throw new System.NotSupportedException("IOProtocol"); set { throw new System.NotSupportedException("IOProtocol"); } }
System.Boolean Ivi.Visa.IMessageBasedSession.SendEndEnabled { get => throw new System.NotSupportedException("SendEndEnabled"); set { SendEnd=value; } }
System.Byte Ivi.Visa.IMessageBasedSession.TerminationCharacter { get => throw new System.NotSupportedException("TerminationCharacter"); set { throw new System.NotSupportedException("TerminationCharacter"); } }
System.Boolean Ivi.Visa.IMessageBasedSession.TerminationCharacterEnabled { get => throw new System.NotSupportedException("TerminationCharacterEnabled"); set { Termination=value; } }
Ivi.Visa.IMessageBasedFormattedIO Ivi.Visa.IMessageBasedSession.FormattedIO { get => throw new System.NotSupportedException("FormattedIO"); }
Ivi.Visa.IMessageBasedRawIO Ivi.Visa.IMessageBasedSession.RawIO { get => this; }
void Ivi.Visa.IMessageBasedSession.AssertTrigger() { throw new System.NotSupportedException("AssertTrigger"); }
void Ivi.Visa.IMessageBasedSession.Clear() { Clears++; }
Ivi.Visa.StatusByteFlags Ivi.Visa.IMessageBasedSession.ReadStatusByte() { return (StatusByteFlags)Status; }
event System.EventHandler<Ivi.Visa.VisaEventArgs> Ivi.Visa.IMessageBasedSession.ServiceRequest { add { throw new System.NotSupportedException(); } remove { throw new System.NotSupportedException(); } }
System.Int32 Ivi.Visa.IVisaSession.EventQueueCapacity { get => throw new System.NotSupportedException("EventQueueCapacity"); set { throw new System.NotSupportedException("EventQueueCapacity"); } }
System.String Ivi.Visa.IVisaSession.HardwareInterfaceName { get => throw new System.NotSupportedException("HardwareInterfaceName"); }
System.Int16 Ivi.Visa.IVisaSession.HardwareInterfaceNumber { get => Board; }
Ivi.Visa.HardwareInterfaceType Ivi.Visa.IVisaSession.HardwareInterfaceType { get => Interface; }
System.String Ivi.Visa.IVisaSession.ResourceClass { get => Class; }
System.Version Ivi.Visa.IVisaSession.ResourceImplementationVersion { get => throw new System.NotSupportedException("ResourceImplementationVersion"); }
Ivi.Visa.ResourceLockState Ivi.Visa.IVisaSession.ResourceLockState { get => throw new System.NotSupportedException("ResourceLockState"); }
System.Int16 Ivi.Visa.IVisaSession.ResourceManufacturerId { get => throw new System.NotSupportedException("ResourceManufacturerId"); }
System.String Ivi.Visa.IVisaSession.ResourceManufacturerName { get => throw new System.NotSupportedException("ResourceManufacturerName"); }
System.String Ivi.Visa.IVisaSession.ResourceName { get => throw new System.NotSupportedException("ResourceName"); }
System.Version Ivi.Visa.IVisaSession.ResourceSpecificationVersion { get => throw new System.NotSupportedException("ResourceSpecificationVersion"); }
System.Boolean Ivi.Visa.IVisaSession.SynchronizeCallbacks { get => throw new System.NotSupportedException("SynchronizeCallbacks"); set { throw new System.NotSupportedException("SynchronizeCallbacks"); } }
System.Int32 Ivi.Visa.IVisaSession.TimeoutMilliseconds { get => throw new System.NotSupportedException("TimeoutMilliseconds"); set { Timeout=value; } }
void Ivi.Visa.IVisaSession.LockResource() { throw new System.NotSupportedException("LockResource"); }
void Ivi.Visa.IVisaSession.LockResource(System.TimeSpan timeout) { throw new System.NotSupportedException("LockResource"); }
void Ivi.Visa.IVisaSession.LockResource(System.Int32 timeoutMilliseconds) { throw new System.NotSupportedException("LockResource"); }
System.String Ivi.Visa.IVisaSession.LockResource(System.TimeSpan timeout,System.String sharedKey) { throw new System.NotSupportedException("LockResource"); }
System.String Ivi.Visa.IVisaSession.LockResource(System.Int32 timeoutMilliseconds,System.String sharedKey) { throw new System.NotSupportedException("LockResource"); }
void Ivi.Visa.IVisaSession.UnlockResource() { throw new System.NotSupportedException("UnlockResource"); }
void Ivi.Visa.IVisaSession.EnableEvent(Ivi.Visa.EventType eventType) { throw new System.NotSupportedException("EnableEvent"); }
void Ivi.Visa.IVisaSession.DisableEvent(Ivi.Visa.EventType eventType) { throw new System.NotSupportedException("DisableEvent"); }
void Ivi.Visa.IVisaSession.DiscardEvents(Ivi.Visa.EventType eventType) { throw new System.NotSupportedException("DiscardEvents"); }
Ivi.Visa.VisaEventArgs Ivi.Visa.IVisaSession.WaitOnEvent(Ivi.Visa.EventType eventType) { throw new System.NotSupportedException("WaitOnEvent"); }
Ivi.Visa.VisaEventArgs Ivi.Visa.IVisaSession.WaitOnEvent(Ivi.Visa.EventType eventType,out Ivi.Visa.EventQueueStatus status) { throw new System.NotSupportedException("WaitOnEvent"); }
Ivi.Visa.VisaEventArgs Ivi.Visa.IVisaSession.WaitOnEvent(Ivi.Visa.EventType eventType,System.Int32 timeoutMilliseconds) { throw new System.NotSupportedException("WaitOnEvent"); }
Ivi.Visa.VisaEventArgs Ivi.Visa.IVisaSession.WaitOnEvent(Ivi.Visa.EventType eventType,System.TimeSpan timeout) { throw new System.NotSupportedException("WaitOnEvent"); }
Ivi.Visa.VisaEventArgs Ivi.Visa.IVisaSession.WaitOnEvent(Ivi.Visa.EventType eventType,System.Int32 timeoutMilliseconds,out Ivi.Visa.EventQueueStatus status) { throw new System.NotSupportedException("WaitOnEvent"); }
Ivi.Visa.VisaEventArgs Ivi.Visa.IVisaSession.WaitOnEvent(Ivi.Visa.EventType eventType,System.TimeSpan timeout,out Ivi.Visa.EventQueueStatus status) { throw new System.NotSupportedException("WaitOnEvent"); }
void System.IDisposable.Dispose() { Closes++;if(FailClose){FailClose=false;throw new System.IO.IOException("close");} }
}
