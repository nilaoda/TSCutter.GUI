using System;
using System.Globalization;
using System.Runtime.InteropServices;

namespace TSCutter.GUI.Utils.Application;

internal static class MuslRuntimeSmokeTest
{
    internal static int Run()
    {
        try
        {
            var architecture = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => "x64",
                Architecture.Arm64 => "arm64",
                _ => throw new PlatformNotSupportedException("Unsupported musl architecture.")
            };
            var expectedRid = $"linux-musl-{architecture}";
            if (!RuntimeInformation.RuntimeIdentifier.StartsWith("linux-musl-", StringComparison.OrdinalIgnoreCase) ||
                VersionChecker.CurrentRid != expectedRid)
                throw new InvalidOperationException($"Expected update RID {expectedRid}; got {VersionChecker.CurrentRid}.");

            foreach (var name in new[] { "en-US", "zh-CN", "zh-TW" })
            {
                if (!string.Equals(CultureInfo.GetCultureInfo(name).Name, name, StringComparison.Ordinal))
                    throw new InvalidOperationException($"Invariant globalization did not preserve culture {name}.");
            }

            Console.WriteLine($"Musl runtime and invariant globalization verified for {expectedRid}.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }
}
