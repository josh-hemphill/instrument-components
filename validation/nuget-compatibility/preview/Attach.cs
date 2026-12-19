using InstrumentComponents.OpenTap.Visa;
using InstrumentComponents.OpenTap;
using InstrumentComponents.Runtime;
public static class Binding
{
    public static void Bind(DmmInstrument meter, DeviceHandle handle) => meter.AttachDevice(handle, ownsHandle: false);
    public static void Register(IOpenTapDeviceProvider provider) => OpenTapVisa.Register(provider);
}
