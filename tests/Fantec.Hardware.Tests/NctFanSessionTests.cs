using Fantec.Core;
using Xunit;

namespace Fantec.Hardware.Tests;

public sealed class NctFanSessionTests : IDisposable
{
    private const string FirstBoot = "11111111111111111111111111111111";
    private const string NextBoot = "22222222222222222222222222222222";
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("fantec-nct-");
    private readonly TestClock _clock = new();

    [Fact]
    public void FlushesOriginalBeforeFirstSetAndRoundsDutyUp()
    {
        var chip = FakeChip.Create(_clock, mode: 0, command: 43);
        var journal = Journal();
        chip.BeforeSet = () => Assert.Equal(new NctFanOriginal(0, 43, true), Journal().Find(chip.Identity, 0)?.Original);
        var session = Session(chip, journal);
        session.Set(50, chip.Observed);
        session.Set(50, chip.Observed);
        Assert.Equal([128], chip.Writes);
        Assert.Equal(50, session.AppliedDuty);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(128)]
    public void SameBootHelperRestartRestoresOriginalModeAndCommand(byte initialMode)
    {
        var chip = FakeChip.Create(_clock, initialMode, 39);
        Session(chip, Journal()).Set(72, chip.Observed);
        Assert.Equal(new NctFanOriginal(128, 184, true), chip.Live);

        var restarted = chip.RestartHelper();
        var journal = Journal();
        var recovery = Session(restarted, journal);
        recovery.Set(83, restarted.Observed);
        Assert.Equal(0, restarted.Captures);
        recovery.Restore();

        Assert.Equal(new NctFanOriginal(initialMode, 39, true), restarted.Live);
        Assert.Empty(journal.Pending);
        Assert.False(File.Exists(JournalPath));
        recovery.Restore();
        Assert.Single(restarted.Restores);
    }

    [Fact]
    public void AnAbandonedHeaderCanBeRestoredBeforeTheNewHelperSetsAnyDuty()
    {
        var chip = FakeChip.Create(_clock, 0, 39);
        Session(chip, Journal()).Set(72, chip.Observed);
        var restarted = chip.RestartHelper();
        var journal = Journal();
        Session(restarted, journal).Restore();
        Assert.Equal(new NctFanOriginal(0, 39, true), restarted.Live);
        Assert.Empty(journal.Pending);
        Assert.Equal(0, restarted.Captures);
        Assert.Empty(restarted.Writes);
    }

    [Fact]
    public void NewBootDiscardsStaleSettingsAndCapturesNewFirmwareOriginal()
    {
        var previous = FakeChip.Create(_clock, 128, 90);
        Session(previous, Journal()).Set(80, previous.Observed);
        var afterReboot = FakeChip.Create(_clock, 0, 22);
        var journal = Journal(NextBoot);
        var session = Session(afterReboot, journal);
        session.Restore();
        Assert.Empty(afterReboot.Restores);
        Assert.Empty(journal.Pending);
        Assert.False(File.Exists(JournalPath));

        session.Set(55, afterReboot.Observed);
        session.Restore();
        Assert.Equal(new NctFanOriginal(0, 22, true), afterReboot.Live);
        Assert.Equal(1, afterReboot.Captures);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("""{"Version":2,"Boot":"11111111111111111111111111111111","Entries":[]}""")]
    [InlineData("""{"Version":1,"Boot":"unknown","Entries":[]}""")]
    [InlineData("""{"Version":1,"Boot":"11111111111111111111111111111111","Entries":[{"Chip":"chip","Index":0,"FanId":"fan","Original":{"Mode":0,"RestoreRequired":true}}]}""")]
    [InlineData("""{"Version":1,"Boot":"11111111111111111111111111111111","Entries":[{"Chip":"chip","Index":16,"FanId":"fan","Original":{"Mode":0,"Command":0,"RestoreRequired":true}}]}""")]
    public void DamagedJournalIsPreservedAndBlocksControlUntilNextBoot(string contents)
    {
        File.WriteAllText(JournalPath, contents);

        var failure = Assert.Throws<InvalidDataException>(() => Journal());
        Assert.Contains("Reboot to resume control", failure.Message);
        var backup = Assert.Single(_directory.GetFiles());
        Assert.Contains(FirstBoot, backup.Name);
        Assert.Equal(contents, File.ReadAllText(backup.FullName));
        Assert.False(File.Exists(JournalPath));

        var restart = Assert.Throws<InvalidDataException>(() => Journal());
        Assert.Contains(backup.Name, restart.Message);
        Assert.Single(_directory.GetFiles());

        Assert.Empty(Journal(NextBoot).Pending);
        Assert.Equal(contents, File.ReadAllText(backup.FullName));
    }

    [Theory]
    [InlineData(FirstBoot)]
    [InlineData(NextBoot)]
    public void DuplicateEntriesAreQuarantinedEvenWhenTheDeclaredBootIsStale(string boot)
    {
        const string entry = """{"Chip":"chip","Index":0,"FanId":"fan","Original":{"Mode":0,"Command":0,"RestoreRequired":true}}""";
        var contents = $$"""{"Version":1,"Boot":"{{boot}}","Entries":[{{entry}},{{entry}}]}""";
        File.WriteAllText(JournalPath, contents);

        var failure = Assert.Throws<InvalidDataException>(() => Journal());
        Assert.Contains("duplicate", failure.Message);
        Assert.False(File.Exists(JournalPath));
        Assert.Equal(contents, File.ReadAllText(Assert.Single(_directory.GetFiles()).FullName));
    }

    [Fact]
    public void LostMutexPreventsInitialWriteAndKeepsExistingBackupOnFailedRestore()
    {
        var chip = FakeChip.Create(_clock, 0, 42);
        var journal = Journal();
        var session = Session(chip, journal);
        chip.MutexFree = false;
        Assert.Throws<FanControlException>(() => session.Set(40, 20));
        Assert.Empty(chip.Writes);
        Assert.Empty(journal.Pending);
        chip.MutexFree = true;
        session.Set(40, 20);

        chip.MutexFree = false;
        Assert.Throws<FanControlException>(session.Restore);
        Assert.True(session.Failed);
        Assert.Single(Journal().Pending);
        chip.MutexFree = true;
        _clock.Advance(5);
        Assert.Null(session.Observe(chip.Observed));
        Assert.False(session.Failed);
        Assert.Empty(Journal().Pending);
        Assert.Equal(new NctFanOriginal(0, 42, true), chip.Live);
    }

    [Fact]
    public void ReprimesSavedOriginalWhenLhmClearsRestoreFlagAfterFailedHandshake()
    {
        var chip = FakeChip.Create(_clock, 128, 43);
        var session = Session(chip, Journal());
        session.Set(60, 20);
        chip.FailedHandshakes = 1;
        session.Restore();
        Assert.Equal(2, chip.Restores.Count);
        Assert.All(chip.Restores, original => Assert.Equal(new NctFanOriginal(128, 43, true), original));
        Assert.Equal(new NctFanOriginal(128, 43, true), chip.Live);
        Assert.Empty(Journal().Pending);
    }

    [Fact]
    public void DoesNotResendWhileObservedOutputMovesAfterDelay()
    {
        var chip = FakeChip.Create(_clock, 0, 51);
        var session = Session(chip, Journal());
        session.Set(80, chip.Observed);
        _clock.Advance(4);
        Assert.Equal(20, chip.Observed);
        Assert.Null(session.Observe(chip.Observed));
        _clock.Advance(2);
        Assert.Equal(27.5, chip.Observed, precision: 6);
        Assert.Null(session.Observe(chip.Observed));
        _clock.Advance(6);
        Assert.Null(session.Observe(chip.Observed));
        Assert.Single(chip.Writes);
        Assert.False(session.Failed);
    }

    [Fact]
    public void ResendsIdenticalCommandAndReportsOneFailureUntilOutputRecovers()
    {
        var chip = FakeChip.Create(_clock, 0, 51);
        chip.Respond = false;
        var session = Session(chip, Journal());
        session.Set(80, chip.Observed);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            _clock.Advance(6);
            Assert.Null(session.Observe(chip.Observed));
        }
        _clock.Advance(6);
        Assert.Contains("not following", session.Observe(chip.Observed));
        Assert.Equal([204, 204, 204], chip.Writes);
        Assert.True(session.Failed);
        _clock.Advance(6);
        Assert.Null(session.Observe(chip.Observed));
        chip.Respond = true;
        _clock.Advance(6);
        Assert.Null(session.Observe(chip.Observed));
        Assert.False(session.Failed);
    }

    [Fact]
    public void ContinuouslyChangingCommandsCannotStarveObservation()
    {
        var chip = FakeChip.Create(_clock, 0, 51);
        chip.Respond = false;
        var session = Session(chip, Journal());
        session.Set(50, chip.Observed);
        var warnings = new List<string>();
        for (var second = 1; second <= 25; second++)
        {
            _clock.Advance(1);
            session.Set(50 + second, chip.Observed);
            if (session.Observe(chip.Observed) is { } warning)
                warnings.Add(warning);
        }
        Assert.Single(warnings);
        Assert.True(session.Failed);
        Assert.Equal(28, chip.Writes.Count);
    }

    [Fact]
    public void RejectsUnmappedChannelsBeforeCaptureOrWrite()
    {
        var chip = FakeChip.Create(_clock, 0, 51);
        var session = new NctFanSession(chip, 4, "unmapped", "Unknown", Journal(), _clock);
        Assert.Throws<FanControlException>(() => session.Set(72, null));
        Assert.Equal(0, chip.Captures);
        Assert.Empty(chip.Writes);
    }

    private string JournalPath => Path.Combine(_directory.FullName, "nct-fan-restore.json");
    private NctFanJournal Journal(string boot = FirstBoot) => new(_directory.FullName, boot);
    private NctFanSession Session(FakeChip chip, NctFanJournal journal) => new(chip, 0, "fan0", "CPU Fan", journal, _clock);

    public void Dispose()
    {
        foreach (var file in _directory.GetFiles())
            file.Delete();
        _directory.Delete();
    }

    private sealed class TestClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(double seconds) => _ticks += TimeSpan.FromSeconds(seconds).Ticks;
    }

    private sealed class FakeChip(TestClock clock, FakeChip.State state) : INctFanDevice
    {
        public string Identity => "nct6687dr:A20:92";
        public List<byte> Writes { get; } = [];
        public List<NctFanOriginal> Restores { get; } = [];
        public int Captures { get; private set; }
        public bool Respond { get; set; } = true;
        public bool MutexFree { get; set; } = true;
        public int FailedHandshakes { get; set; }
        public Action? BeforeSet { get; set; }

        public NctFanOriginal Live => state.Live;
        public double Observed
        {
            get
            {
                var now = clock.GetTimestamp();
                var active = Math.Max(state.LastRead, state.AppliesAt);
                if (Respond && now > active)
                {
                    var allowed = clock.GetElapsedTime(active, now).TotalSeconds * 5;
                    var target = state.Live.Command * 100d / 255;
                    state.Output += Math.Clamp(target - state.Output, -allowed, allowed);
                }
                state.LastRead = now;
                return state.Output;
            }
        }

        public static FakeChip Create(TestClock clock, byte mode, byte command) =>
            new(clock, new State { Live = new NctFanOriginal(mode, command, true), Output = command * 100d / 255 });
        public FakeChip RestartHelper() => new(clock, state);
        public bool IsMapped(int index) => index is >= 0 and <= 3 or >= 9 and <= 15;

        public NctFanOriginal CaptureOriginal(int index)
        {
            if (!MutexFree) throw new FanControlException("Busy");
            Captures++;
            return state.Live;
        }

        public void SetDuty(int index, NctFanOriginal original, byte command)
        {
            if (!MutexFree) throw new FanControlException("Busy");
            BeforeSet?.Invoke();
            _ = Observed;
            state.Live = new NctFanOriginal(128, command, true);
            state.AppliesAt = clock.GetTimestamp() + TimeSpan.FromSeconds(4.5).Ticks;
            Writes.Add(command);
        }

        public bool TryRestore(int index, NctFanOriginal original)
        {
            if (!MutexFree) return false;
            Restores.Add(original);
            if (FailedHandshakes > 0)
            {
                FailedHandshakes--;
                return false;
            }
            state.Live = original;
            return true;
        }

        internal sealed class State
        {
            public required NctFanOriginal Live { get; set; }
            public double Output { get; set; }
            public long LastRead { get; set; }
            public long AppliesAt { get; set; }
        }
    }
}
