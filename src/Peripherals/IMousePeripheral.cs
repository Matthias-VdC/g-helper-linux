using GHelper.Linux.Peripherals.Mouse;

namespace GHelper.Linux.Peripherals;

/// <summary>
/// Common interface for all mouse peripherals (ASUS).
/// Implemented by AsusMouse. Consumed by MouseWindow
/// and PeripheralsProvider. Capability methods (Has*, Supported*) drive
/// UI visibility -- sections are hidden when a feature is unsupported.
/// </summary>
public interface IMousePeripheral : IPeripheral, IDisposable
{
    int ProfileCount();
    int DPIProfileCount();
    uint MaxDPI();
    uint MinDPI();
    uint DPIIncrement();
    int MaxBrightness();
    bool HasXYDPI();
    bool HasAngleSnapping();
    bool HasAngleTuning();
    bool HasDPIColors();
    bool HasAutoPowerOff();
    bool HasLowBatteryWarning();
    bool HasDebounce();
    bool HasAcceleration();
    bool HasMotionSync();
    bool HasZoneMode();
    bool CanChangeDPICount();
    int AngleTuningStep();
    PollingRate[] SupportedPollingrates();
    LightingMode[] SupportedLightingModes();
    LightingZone[] SupportedLightingZones();

    int DpiProfile { get; set; }
    int CurrentDPIProfileCount { get; set; }
    AsusMouseDPI[] DpiSettings { get; }
    PollingRate PollingRate { get; set; }
    bool AngleSnapping { get; set; }
    int AngleAdjustmentDegrees { get; set; }
    DebounceTime Debounce { get; set; }
    bool MotionSync { get; set; }
    bool ZoneMode { get; set; }
    PowerOffSetting PowerOff { get; set; }
    LiftOffDistance LiftOff { get; set; }
    byte LowBatteryWarning { get; set; }
    LightingSetting[] LightingSettings { get; }

    bool IsDeviceConnected();
    void Connect();
    void Disconnect();

    void WriteDPI();
    void WritePollingRate();
    void WriteLiftOffDistance();
    void WriteDebounce();
    void WriteLightingSetting();
    void WriteMotionSync();
    void WriteAngleSnapping();
    void WritePowerOff();
    void WriteLowBatteryWarning();
    void WriteColorDirect(Avalonia.Media.Color color);
}
