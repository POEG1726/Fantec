using System.Reflection;
using Fantec.Core;
using LibreHardwareMonitor.Hardware;

namespace Fantec.Hardware;

internal sealed class LhmNctFanDevice : INctFanDevice
{
    private const string ReviewedBuild = "0.9.7-pre785+9e2d677cefff5c614ecc38da88fbc447eb478e2a";
    private const string SuperIoType = "LibreHardwareMonitor.Hardware.Motherboard.SuperIOHardware";
    private const string NctType = "LibreHardwareMonitor.Hardware.Motherboard.Lpc.Nct677X";
    private const int MutexTimeoutMilliseconds = 200;
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private readonly byte[] _modes;
    private readonly byte[] _commands;
    private readonly bool[] _promised;
    private readonly ushort[] _mappedCommands;
    private readonly bool _isDr;
    private readonly int[]? _bits;
    private readonly Func<int, bool>? _validDr;
    private readonly Func<int, bool> _waitIsaBus;
    private readonly Action _releaseIsaBus;
    private readonly Action<int> _save;
    private readonly Action<int> _restore;
    private readonly Action<int, byte?> _set;

    public static string? ChipName(IHardware hardware)
    {
        var identifier = hardware.Identifier.ToString().Split('/', StringSplitOptions.RemoveEmptyEntries);
        return identifier is ["lpc", "nct6683d" or "nct6686d" or "nct6687d" or "nct6687dr", _]
            ? identifier[1] : null;
    }

    public LhmNctFanDevice(IHardware hardware, string chip)
    {
        var assembly = typeof(Computer).Assembly;
        if (assembly.GetName().Name != "LibreHardwareMonitorLib" || assembly.GetName().Version != new Version(0, 9, 7, 0) ||
            assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion != ReviewedBuild)
            throw new InvalidDataException($"Expected LibreHardwareMonitor {ReviewedBuild}.");
        var wrapper = hardware.GetType();
        if (wrapper.FullName != SuperIoType || wrapper.Assembly != assembly)
            throw new InvalidDataException("The LibreHardwareMonitor Super I/O wrapper did not match.");
        var device = wrapper.GetField("_superIO", Instance)?.GetValue(hardware);
        if (device is null || device.GetType().FullName != NctType || device.GetType().Assembly != assembly)
            throw new InvalidDataException("The LibreHardwareMonitor NCT chip implementation did not match.");
        var type = device.GetType();
        if (!string.Equals(type.GetProperty("Chip", Instance)?.GetValue(device)?.ToString(), chip, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The detected Nuvoton model did not match its LibreHardwareMonitor identifier.");

        var port = Field<ushort>(device, "_port");
        var revision = Field<byte>(device, "_revision");
        Identity = $"{hardware.Identifier}:{port:X4}:{revision:X2}";
        _modes = Field<byte[]>(device, "_initialFanControlMode");
        _commands = Field<byte[]>(device, "_initialFanPwmCommand");
        _promised = Field<bool[]>(device, "_restoreDefaultFanControlRequired");
        _mappedCommands = Field<ushort[]>(device, "FAN_PWM_COMMAND_REG");
        if (_modes.Length != _commands.Length || _commands.Length != _promised.Length || _modes.Length == 0)
            throw new InvalidDataException("LibreHardwareMonitor Nuvoton restore fields have incompatible lengths.");

        _save = Method(type, "SaveDefaultFanControl", Instance, typeof(void), typeof(int)).CreateDelegate<Action<int>>(device);
        _restore = Method(type, "RestoreDefaultFanControl", Instance, typeof(void), typeof(int)).CreateDelegate<Action<int>>(device);
        _set = Method(type, "SetControl", Instance, typeof(void), typeof(int), typeof(byte?)).CreateDelegate<Action<int, byte?>>(device);
        _isDr = chip == "nct6687dr";
        if (_isDr)
        {
            _bits = Field<int[]>(device, "FAN_CONTROL_MODE_BIT");
            _validDr = Method(type, "IsNct6687DrFanControlValid", Instance, typeof(bool), typeof(int))
                .CreateDelegate<Func<int, bool>>(device);
        }
        var mutexes = assembly.GetType("LibreHardwareMonitor.Hardware.Mutexes")
            ?? throw new InvalidDataException("LibreHardwareMonitor ISA mutex is unavailable.");
        _waitIsaBus = Method(mutexes, "WaitIsaBus", Static, typeof(bool), typeof(int)).CreateDelegate<Func<int, bool>>();
        _releaseIsaBus = Method(mutexes, "ReleaseIsaBus", Static, typeof(void)).CreateDelegate<Action>();
    }

    public string Identity { get; }

    public bool IsMapped(int index) => index >= 0 && index < _modes.Length && index < _mappedCommands.Length &&
        _mappedCommands[index] != 0xFFF &&
        (_isDr ? _bits is { } bits && index < bits.Length && bits[index] is >= 0 and < 8 && _validDr!(index)
            : index < 8);

    public NctFanOriginal CaptureOriginal(int index)
    {
        if (!_waitIsaBus(MutexTimeoutMilliseconds))
            throw new FanControlException("The LibreHardwareMonitor ISA bus is busy while saving the original fan setting.");
        try
        {
            return _promised[index] ? Cached(index) : Probe(index);
        }
        finally
        {
            _releaseIsaBus();
        }
    }

    public void SetDuty(int index, NctFanOriginal original, byte command)
    {
        ValidateOriginal(index, original);
        // Bypass Control.SetSoftware's same-value coalescing. LHM SetControl
        // still owns the ISA mutex and its model-specific command handshake.
        Cache(index, original);
        _set(index, command);
        if (!_waitIsaBus(MutexTimeoutMilliseconds))
            throw new FanControlException("The LibreHardwareMonitor ISA bus is busy while verifying the fan command.");
        try
        {
            var current = Probe(index);
            if (current.Mode != ManualMask(index) || current.Command != command)
                throw new FanControlException("LibreHardwareMonitor could not verify the Nuvoton fan command.");
        }
        finally
        {
            _releaseIsaBus();
        }
    }

    public bool TryRestore(int index, NctFanOriginal original)
    {
        ValidateOriginal(index, original);
        if (!_waitIsaBus(MutexTimeoutMilliseconds))
            return false;
        try
        {
            Cache(index, original);
            _restore(index);
            var verified = Probe(index) == original;
            Cache(index, original with { RestoreRequired = !verified });
            return verified;
        }
        finally
        {
            _releaseIsaBus();
        }
    }

    private byte ManualMask(int index) => (byte)(1 << (_isDr ? _bits![index] : index));

    private void ValidateOriginal(int index, NctFanOriginal original)
    {
        if (!original.RestoreRequired || original.Mode != 0 && original.Mode != ManualMask(index))
            throw new FanControlException("The saved Nuvoton manual mode is invalid for this fan channel.");
    }

    private NctFanOriginal Probe(int index)
    {
        var previous = Cached(index);
        try
        {
            _promised[index] = false;
            _save(index);
            return Cached(index);
        }
        finally
        {
            Cache(index, previous);
        }
    }

    private NctFanOriginal Cached(int index) => new(_modes[index], _commands[index], _promised[index]);

    private void Cache(int index, NctFanOriginal entry)
    {
        _modes[index] = entry.Mode;
        _commands[index] = entry.Command;
        _promised[index] = entry.RestoreRequired;
    }

    private static T Field<T>(object instance, string name)
    {
        var field = instance.GetType().GetField(name, Instance);
        return field?.FieldType == typeof(T) && field.GetValue(instance) is T value ? value
            : throw new InvalidDataException($"LibreHardwareMonitor field '{name}' is incompatible.");
    }

    private static MethodInfo Method(Type type, string name, BindingFlags flags, Type result, params Type[] parameters)
    {
        var method = type.GetMethod(name, flags, binder: null, parameters, modifiers: null);
        return method?.ReturnType == result ? method
            : throw new InvalidDataException($"LibreHardwareMonitor method '{name}' is incompatible.");
    }
}
