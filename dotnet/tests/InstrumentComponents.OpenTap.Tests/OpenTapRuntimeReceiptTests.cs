using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace InstrumentComponents.OpenTap.Tests;

public sealed class OpenTapRuntimeReceiptTests
{
    [Fact]
    public void ActualRuntimeAndArchitectureMatchTheRequestedCiCell()
    {
        var expected = Environment.GetEnvironmentVariable("INSTRUMENT_COMPONENTS_EXPECTED_RUNTIME_MAJOR");
        if (expected is not null) Assert.Equal(int.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), Environment.Version.Major);
        Assert.Equal(Architecture.X64, RuntimeInformation.ProcessArchitecture);
        var receipt = new
        {
            actualRuntime = Environment.Version.ToString(), framework = RuntimeInformation.FrameworkDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(), os = RuntimeInformation.OSDescription,
            openTapAssembly = typeof(global::OpenTap.TestPlan).Assembly.GetName().Version!.ToString(),
            pluginAssembly = typeof(DeviceInstrument).Assembly.GetName().Version!.ToString(),
            loadedAssemblies = AppDomain.CurrentDomain.GetAssemblies().Where(a=>!a.IsDynamic && File.Exists(a.Location)).OrderBy(a=>a.FullName).Select(a=>new { identity=a.FullName, sha256=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(a.Location))).ToLowerInvariant() }).ToArray(),
            stepCount = OpenTapCatalog.StepTypes().Count, hardwareValidated = false, nativeAotClaim = false,
        };
        var text = JsonSerializer.Serialize(receipt); Console.WriteLine(text);
        var path = Environment.GetEnvironmentVariable("INSTRUMENT_COMPONENTS_RUNTIME_RECEIPT");
        if (path is not null) { Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!); File.WriteAllText(path, text); }
    }
}
