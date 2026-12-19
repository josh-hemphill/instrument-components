using InstrumentComponents.OpenTap.Visa;
using InstrumentComponents.OpenTap;
using InstrumentComponents.Scpi;
public static class Binding
{
    public static void Bind(DmmInstrument meter, IScpiIo session) => meter.AttachSession(session);
    public static void Register() => OpenTapVisa.Register();
}
