using System.Buffers.Binary;

namespace Fantec.Bios;

public sealed record FirmwareVariable(byte[] Data, uint Attributes);

public sealed record FirmwareWriteReview(FirmwareVariable Before, FirmwareVariable After, string VerifiedBackupPath);

public interface IFirmwareVariableStore
{
    FirmwareVariable Read();

    void Apply(FirmwareVariable before, FirmwareVariable after, string backupPath,
        Func<FirmwareWriteReview, bool> confirm);
}

public sealed class MemoryFirmwareVariableStore : IFirmwareVariableStore
{
    private readonly object _gate = new();
    private FirmwareVariable _value;

    public MemoryFirmwareVariableStore(FirmwareVariable initial) => _value = FirmwarePatch.Copy(initial);

    public FirmwareVariable Read()
    {
        lock (_gate)
            return FirmwarePatch.Copy(_value);
    }

    public void Apply(FirmwareVariable before, FirmwareVariable after, string backupPath,
        Func<FirmwareWriteReview, bool> confirm)
    {
        lock (_gate)
            FirmwarePatch.Apply(Read, value => _value = FirmwarePatch.Copy(value), before, after, backupPath, confirm);
    }
}

public sealed class FileFirmwareVariableStore(string path, uint attributes = 7) : IFirmwareVariableStore
{
    private readonly object _gate = new();
    private readonly string _path = Path.GetFullPath(path);

    public FirmwareVariable Read()
    {
        var data = File.ReadAllBytes(_path);
        if (data.Length != HwmSetupData.Size)
            throw new InvalidDataException($"Expected exactly {HwmSetupData.Size} bytes.");
        return new FirmwareVariable(data, attributes);
    }

    public void Apply(FirmwareVariable before, FirmwareVariable after, string backupPath,
        Func<FirmwareWriteReview, bool> confirm)
    {
        lock (_gate)
            FirmwarePatch.Apply(Read, Write, before, after, backupPath, confirm);
    }

    private void Write(FirmwareVariable value)
    {
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(value.Data);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}

public static class FirmwarePatch
{
    public static FirmwareVariable ReadBackup(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length != HwmSetupData.Size + sizeof(uint))
            throw new InvalidDataException("The backup length is invalid.");
        return new FirmwareVariable(bytes[sizeof(uint)..], BinaryPrimitives.ReadUInt32LittleEndian(bytes));
    }

    public static void Apply(Func<FirmwareVariable> read, Action<FirmwareVariable> write, FirmwareVariable before,
        FirmwareVariable after, string backupPath, Func<FirmwareWriteReview, bool> confirm)
    {
        ArgumentNullException.ThrowIfNull(confirm);
        before = Copy(before);
        after = Copy(after);
        if (before.Attributes != after.Attributes || !HwmSetupData.IsPermittedPatch(before.Data, after.Data))
            throw new InvalidDataException("The change is outside the allowed HwmSetupData fields or attributes.");
        Verify(before, read(), "The variable differs from the supplied base. Export a fresh plan.");
        var verifiedBackupPath = Path.GetFullPath(backupPath);
        using (var stream = new FileStream(verifiedBackupPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            Span<byte> header = stackalloc byte[sizeof(uint)];
            BinaryPrimitives.WriteUInt32LittleEndian(header, before.Attributes);
            stream.Write(header);
            stream.Write(before.Data);
            stream.Flush(flushToDisk: true);
        }
        Verify(before, ReadBackup(verifiedBackupPath), "The backup verification failed.");
        if (!confirm(new FirmwareWriteReview(Copy(before), Copy(after), verifiedBackupPath)))
            throw new OperationCanceledException("The verified patch was not confirmed.");
        Verify(before, ReadBackup(verifiedBackupPath), "The confirmed backup no longer matches the original.");
        Verify(before, read(), "The variable changed while the patch was being reviewed.");
        write(Copy(after));
        Verify(after, read(), "Read-back did not match the confirmed patch. The original backup is available.");
    }

    public static FirmwareVariable Copy(FirmwareVariable variable)
    {
        if (variable.Data.Length != HwmSetupData.Size)
            throw new InvalidDataException($"HwmSetupData must be exactly {HwmSetupData.Size} bytes.");
        return variable with { Data = variable.Data.ToArray() };
    }

    private static void Verify(FirmwareVariable expected, FirmwareVariable actual, string message)
    {
        if (expected.Attributes != actual.Attributes || !expected.Data.AsSpan().SequenceEqual(actual.Data))
            throw new IOException(message);
    }
}
