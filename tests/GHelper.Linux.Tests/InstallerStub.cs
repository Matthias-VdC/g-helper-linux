// Minimal stubs for types that NvidiaProcessScanner.cs and GPUModeControl.cs
// reference but that are too heavy (Avalonia, I18n, etc.) for the test build.

using GHelper.Linux.Platform;


namespace GHelper.Linux
{
    internal static class App
    {
        public static IHardwareControl? Wmi => null;

        public static IPowerManager? Power => null;

        // LinuxNvidiaGpuControl uses App.System?.ShowNotification(); null = no-op.
        public static ISystemIntegration? System => null;

        // GPUModeControl calls App.Mode?.WaitForApply(); null = no-op.
        internal sealed class ModeControlStub
        {
            public void WaitForApply() { }
        }

        public static ModeControlStub? Mode => null;
    }
}
