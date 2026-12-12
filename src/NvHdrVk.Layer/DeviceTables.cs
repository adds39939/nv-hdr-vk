using NvHdrVk.Core.Diagnostics;
using NvHdrVk.Core.Settings;
using NvHdrVk.Core.Threading;
using NvHdrVk.Core.Time;
using NvHdrVk.Core.TrueHdr;
using NvHdrVk.Pipeline;
using NvHdrVk.Vulkan;
using Vortice.Vulkan;

namespace NvHdrVk.Layer;

/// <summary>
/// TrueHDR for one device, as a table: which table the settings want, getting it onto the GPU, and
/// which one conversions use now. Three parties touch it, each in its own part:
/// <list type="bullet">
/// <item>
/// <b>A present</b> (<see cref="OnPresent"/>, under <see cref="PresentLock"/>): sees a change of settings and asks for
/// a table; submits the upload of one that has been prepared, on the queue the game is presenting on, which is the
/// only moment a queue is the layer's to use; notices that an upload has executed and makes that table the one in
/// use. It reads no file and waits for nothing, and allocates nothing but once: the helper thread is started by the
/// first present that asks for a table when no swapchain was made with TrueHDR in the settings.
/// </item>
/// <item>
/// <b>The helper thread</b> (<see cref="Work"/>, under <see cref="WorkLock"/>; see <see cref="TableWorker"/>): reads
/// the table from the cache into staging memory, or starts <c>nvhdr build-table</c> and waits for its file; frees
/// what uploads leave behind; destroys tables nothing uses any more.
/// </item>
/// <item><b>Device destruction</b> (<see cref="Close"/>): everything goes, on the thread that destroys the device.</item>
/// </list>
/// Until a table is in use, and whenever one cannot be had, the SDR picture is shown inside HDR as it is:
/// the game never waits for TrueHDR.
/// </summary>
internal sealed unsafe class DeviceTables
{
    /// <summary>
    /// How long the builder is given before the table is given up on. It takes a third of a second, most of it loading
    /// the SDK; a builder that finds another at work on the same table waits a minute for it, and has to have said
    /// how that ended before this runs out.
    /// </summary>
    public const long BuilderTimeoutNs = 75_000_000_000;

    /// <summary>
    /// How long after the builder's first process ended its second, which does the work, is given to take the table's
    /// lock before a lock that nobody holds is read as "it has ended". It takes the lock within milliseconds of
    /// starting; this is for a machine that is busy compiling a game's shaders.
    /// </summary>
    public const long WorkerGraceNs = 5_000_000_000;

    private const long LockLookEveryNs = 500_000_000;

    /// <summary>
    /// How long the settings must have asked for the same table before a builder is started for it: a slider being
    /// dragged passes through dozens of tables, and each builder is a process that loads the SDK. A table that is in
    /// the cache is read at once.
    /// </summary>
    public const long SettleNs = 250_000_000;

    /// <summary>No more failures than this are said in the log for one device.</summary>
    private const int FailuresLogged = 8;

    /// <summary>
    /// After this many builds that came to nothing no builder is started for the device any more: what stopped them
    /// (no SDK, no CUDA) stops the next one too, and a slider would start one for every value it rests on. Tables that
    /// are in the cache are still read.
    /// </summary>
    private const int BuildsGivenUpAfter = 4;

    /// <summary>
    /// A prepared upload is for a queue of one family. Presents of another family leave it for one of its own this many
    /// times, then ask for it again for theirs: the game has stopped presenting on the first.
    /// </summary>
    private const int MismatchesBeforeAskingAgain = 120;

    private const long KeyMask = (1L << 34) - 1;
    private const long ValidBit = 1L << 41;

    /// <summary>Where a request's serial number begins: 21 bits above the valid bit.</summary>
    private const int SerialShift = 42;

    private readonly DeviceState _state;
    private readonly HdrPipeline _pipeline;
    private readonly Lock _gate = new();

    // What a present hands to the helper thread, under _gate. Room is made on the helper thread, never at a present.
    private readonly List<TableUpload> _toFinish = new(8);
    private readonly List<TableUpload> _toDispose = new(8);
    private readonly List<LookupTable> _retired = new(8);

    // A present's own, under PresentLock.
    private long _settingsVersion = -1;
    private bool _wantsTable;
    private long _wantedKey;
    private TableUpload? _uploading;
    private long _uploadingKey;
    private long _uploadingRequest;
    private long _uploadingAskedNs;
    private int _asks;
    private LookupTable? _current;
    private long _currentKey;
    private bool _uploadsFail;
    private int _mismatches;
    private long _askedNs;

    // Between the two: what is asked for (a packed key and queue family, 0 for nothing), what has been prepared, and
    // the last table that could not be had.
    private long _requested;
    private Prepared? _prepared;
    private long _failed;
    private int _registered;
    private bool _busy;

    // The helper thread's own, under WorkLock.
    private readonly List<TableUpload> _finishing = new(8);
    private readonly List<TableUpload> _disposing = new(8);
    private readonly List<LookupTable> _waitingToDie = new(8);
    private long _jobRequest;
    private Job _job;
    private TableUpload? _jobUpload;
    private string? _jobPath;
    private string? _jobMissing;
    private long _jobUnusableTicks;
    private bool _jobBuilds;
    private int _buildsFailed;
    private long _jobStartedNs;
    private long _jobDeadlineNs;
    private int _builderProcess;
    private long _builderGoneNs;
    private long _lockLookedNs;
    private bool _closed;

    public DeviceTables(DeviceState state, HdrPipeline pipeline, bool supported)
    {
        _state = state;
        _pipeline = pipeline;
        Supported = supported;
    }

    private enum Job
    {
        Idle,
        Start,
        Settling,
        Building,
    }

    /// <summary>Held by a present from <see cref="OnPresent"/> until its swapchains have been given the table: two threads presenting on two queues take turns.</summary>
    public Lock PresentLock { get; } = new();

    /// <summary>Held by the helper thread while it works for this device, and by <see cref="Close"/>.</summary>
    public Lock WorkLock { get; } = new();

    /// <summary>False when the device cannot have a 3D texture of the table's format: TrueHDR is then never tried.</summary>
    public bool Supported { get; }

    /// <summary>True while the helper thread has something to wait for on this device's behalf, so it should look again soon.</summary>
    public bool IsBusy => Volatile.Read(ref _busy);

    /// <summary>True when an upload is waiting for a present to submit it.</summary>
    public bool HasPrepared => Volatile.Read(ref _prepared) is not null;

    /// <summary>The table conversions on this device are looked up in when the settings ask for it; null before the first is on the GPU.</summary>
    public LookupTable? Current => _current;

    /// <summary>The peak of the settings <see cref="Current"/> was built for, which is where it puts white; 0 before the first table.</summary>
    public int CurrentPeakNits => _current is null ? 0 : Unpack(_currentKey).PeakNits;

    /// <summary>Tables that went into use on this device.</summary>
    public int TablesUsed { get; private set; }

    /// <summary>Tables that could not be had.</summary>
    public int TableFailures => Volatile.Read(ref _failures);

    private int _failures;
    private string? _failure;

    /// <summary>
    /// Why the table the settings ask for cannot be had, while that is so and conversions have no table because of it:
    /// null otherwise. Read by any thread; what the present thread last decided.
    /// </summary>
    public string? Failure
    {
        get
        {
            if (!Supported)
            {
                return "this GPU cannot have its table, a 256x256x256 texture of the HDR10 format";
            }

            var failed = Volatile.Read(ref _uploadsFail) || (Volatile.Read(ref _wantedKey) == Volatile.Read(ref _failed) && Volatile.Read(ref _wantedKey) != Volatile.Read(ref _currentKey));
            return Volatile.Read(ref _wantsTable) && failed ? Volatile.Read(ref _failure) : null;
        }
    }

    /// <summary>From asking for the last table that went into use (as that ask was when its upload was submitted) to its upload having executed.</summary>
    public long LastReadyNs { get; private set; }

    /// <summary>Makes sure the helper thread exists and knows this device. Once; any thread.</summary>
    public void EnsureWorker()
    {
        if (Interlocked.Exchange(ref _registered, 1) == 0)
        {
            TableWorker.Register(this);
        }
    }

    /// <summary>
    /// A present's part. Returns the table this present's conversions are to be looked up in, or null for SDR inside
    /// HDR: the table the settings ask for once it is on the GPU, the one before it while a new one is on its way, and
    /// none when the one asked for cannot be had (<see cref="Failure"/> then says why).
    /// </summary>
    public LookupTable? OnPresent(VkQueue queue, uint family, Snapshot<ResolvedSettings> snapshot)
    {
        // Only ever forwards: of two threads presenting at once, one may still hold the settings from before a change.
        if (snapshot.Version > _settingsVersion)
        {
            _settingsVersion = snapshot.Version;
            var hdr = snapshot.Value.Hdr;
            _wantsTable = Supported && hdr.Enabled;
            _wantedKey = _wantsTable ? Pack(TrueHdrTableKey.Of(hdr), 0) & KeyMask : 0;
        }

        if (!_wantsTable || _uploadsFail)
        {
            // An upload that was on its way when TrueHDR was switched off still arrives, and is given back.
            if (_uploading is { } unused && unused.IsDone())
            {
                Arrived(unused);
            }

            // The table in use stays on the GPU for when TrueHDR is switched back on; one not yet uploaded does not.
            if (Volatile.Read(ref _prepared) is not null && Interlocked.Exchange(ref _prepared, null) is { } unwanted)
            {
                // Asked for again if the settings come back to it.
                Interlocked.CompareExchange(ref _requested, 0, unwanted.Request);
                Discard(unwanted);
            }

            return null;
        }

        if (_wantedKey != _currentKey && _wantedKey != _uploadingKey && (Volatile.Read(ref _requested) & KeyMask) != _wantedKey)
        {
            // Asked for with this present's queue family: the upload is submitted on a queue of it.
            Ask(family);
        }

        if (_uploading is null && Volatile.Read(ref _prepared) is not null)
        {
            Submit(queue, family);
        }

        if (_uploading is { } uploading && uploading.IsDone())
        {
            Arrived(uploading);
        }

        return _wantedKey == _currentKey || _wantedKey != Volatile.Read(ref _failed) ? _current : null;
    }

    /// <summary>
    /// An upload has executed. Its table becomes the one in use when it is still the one the settings ask for; when
    /// they moved on while it was on its way it is destroyed unused, and asked for again if they come back to it.
    /// </summary>
    private void Arrived(TableUpload uploading)
    {
        var table = uploading.Table;
        var wanted = _wantsTable && !_uploadsFail && _uploadingKey == _wantedKey;
        lock (_gate)
        {
            // What goes to _retired the helper thread destroys once nothing names it: the table before, or this one.
            if (!wanted)
            {
                _retired.Add(table);
            }
            else if (_current is { } before)
            {
                _retired.Add(before);
            }

            _toFinish.Add(uploading);
        }

        if (wanted)
        {
            _current = table;
            _currentKey = _uploadingKey;
            TablesUsed++;
            LastReadyNs = MonotonicClock.NowNs - _uploadingAskedNs;
        }
        else
        {
            Interlocked.CompareExchange(ref _requested, 0, _uploadingRequest);
        }

        _uploading = null;
        _uploadingKey = 0;
        _uploadingRequest = 0;
        TableWorker.Wake();
    }

    /// <summary>The helper thread's part: whatever there is to do for this device that needs no queue.</summary>
    public void Work()
    {
        if (_closed)
        {
            return;
        }

        lock (_gate)
        {
            _finishing.AddRange(_toFinish);
            _disposing.AddRange(_toDispose);
            _waitingToDie.AddRange(_retired);
            _toFinish.Clear();
            _toDispose.Clear();
            _retired.Clear();
        }

        foreach (var upload in _finishing)
        {
            upload.Finish();
        }

        if (_finishing.Count != 0)
        {
            // A table has just gone into use: what the present said about it reaches the log now, not when the game ends.
            LayerLog.Flush();
        }

        foreach (var upload in _disposing)
        {
            upload.Dispose();
        }

        _finishing.Clear();
        _disposing.Clear();
        for (var i = _waitingToDie.Count - 1; i >= 0; i--)
        {
            // A table before the one in use: nothing takes it up again, so once nothing names it nothing ever will.
            if (_waitingToDie[i].Users == 0)
            {
                _waitingToDie[i].Dispose();
                _waitingToDie.RemoveAt(i);
            }
        }

        var request = Volatile.Read(ref _requested);
        if (request != _jobRequest)
        {
            // The settings moved on (or the game presents from another queue family) while a table was on its way.
            DropJob();
            _jobRequest = request;
            _job = request == 0 ? Job.Idle : Job.Start;
        }

        try
        {
            switch (_job)
            {
                case Job.Start:
                    Start();
                    break;
                case Job.Settling:
                    StartBuilder();
                    break;
                case Job.Building:
                    WatchBuilder();
                    break;
            }
        }
#pragma warning disable CA1031 // Whatever goes wrong with a table, the game goes on, with SDR inside HDR.
        catch (Exception e)
#pragma warning restore CA1031
        {
            Fail(e.Message);
        }

        Volatile.Write(ref _busy, _job is Job.Settling or Job.Building);
    }

    /// <summary>
    /// The device is being destroyed: the game has finished with everything on it, so everything of the tables' is
    /// destroyed here and now. Waits for the helper thread if it is in the middle of something for this device (a
    /// file being read: tens of milliseconds from a disk that is awake, as long as the file system takes otherwise),
    /// and up to a second for an upload that is executing.
    /// </summary>
    public void Close()
    {
        lock (WorkLock)
        {
            _closed = true;
            DropJob();
            Interlocked.Exchange(ref _prepared, null)?.Upload.Dispose();
            if (_uploading is { } uploading)
            {
                uploading.Wait(1_000_000_000);
                uploading.Dispose();
                _uploading = null;
            }

            foreach (var upload in _toFinish)
            {
                // Its table is the one in use, or was: destroyed below.
                upload.Finish();
            }

            foreach (var upload in _toDispose)
            {
                upload.Dispose();
            }

            foreach (var table in _retired)
            {
                table.Dispose();
            }

            foreach (var table in _waitingToDie)
            {
                table.Dispose();
            }

            _current?.Dispose();
            _current = null;
            _currentKey = 0;
            _toFinish.Clear();
            _toDispose.Clear();
            _retired.Clear();
            _waitingToDie.Clear();
        }

        // Last: a builder's process handed over above is the helper thread's to reap, and it ends with the last device.
        TableWorker.Unregister(this);
        TableWorker.Wake();
    }

    /// <summary>
    /// The device has gone without <see cref="Close"/> (the layer did not see it destroyed): the helper thread stops
    /// working for it, and nothing is destroyed, for there is no device left to destroy it on.
    /// </summary>
    public void Abandon()
    {
        lock (WorkLock)
        {
            _closed = true;
            if (_builderProcess != 0)
            {
                TableWorker.Adopt(_builderProcess);
                _builderProcess = 0;
            }
        }

        TableWorker.Unregister(this);
        TableWorker.Wake();
    }

    /// <summary>The four numbers of a table and the queue family its upload is for, in one word that is never 0.</summary>
    private static long Pack(in TrueHdrTableKey key, uint family) =>
        ValidBit | ((long)(family & 0x3F) << 35) | ((long)key.PeakNits << 23) | ((long)key.MiddleGrey << 16) | ((long)key.TrueHdrContrast << 8) | (long)key.TrueHdrSaturation;

    private static TrueHdrTableKey Unpack(long packed) =>
        TrueHdrTableKey.FromTrueHdr((int)((packed >> 23) & 0x7FF), (int)((packed >> 16) & 0x7F), (int)((packed >> 8) & 0xFF), (int)(packed & 0xFF));

    private static uint FamilyOf(long packed) => (uint)((packed >> 35) & 0x3F);

    private static string Describe(TableFileStatus status, string? detail) =>
        detail is null ? status.ToString() : $"{status}: {detail}";

    private void Ask(uint family)
    {
        // Usually done when the swapchain was created; not when the settings only now ask for TrueHDR.
        EnsureWorker();
        _askedNs = MonotonicClock.NowNs;
        _mismatches = 0;

        // Numbered, so that the helper thread sees an ask for what it prepared last as the new ask it is: the one
        // before may have been answered, discarded at a present and asked for again between two of its looks.
        var serial = (long)(++_asks & 0x1FFFFF) << SerialShift;
        Volatile.Write(ref _requested, Pack(Unpack(_wantedKey), family) | serial);
        TableWorker.Wake();
    }

    private void Submit(VkQueue queue, uint family)
    {
        var prepared = Interlocked.Exchange(ref _prepared, null);
        if (prepared is null)
        {
            return;
        }

        var upload = prepared.Upload;
        if ((prepared.Request & KeyMask) != _wantedKey)
        {
            // The settings moved on while it was being prepared. When they have gone back to the table in use nothing
            // is asked for now, and this one is asked for again if they come back to it.
            Interlocked.CompareExchange(ref _requested, 0, prepared.Request);
        }
        else if (upload.QueueFamily != family)
        {
            if (++_mismatches < MismatchesBeforeAskingAgain)
            {
                // Left for a present on a queue of its family, unless a newer one has been prepared meanwhile.
                if (Interlocked.CompareExchange(ref _prepared, prepared, null) is null)
                {
                    return;
                }
            }
            else
            {
                Ask(family);
            }
        }
        else
        {
            var result = upload.Submit(queue);
            if (result == VkResult.Success)
            {
                _uploading = upload;
                _uploadingKey = _wantedKey;
                _uploadingRequest = prepared.Request;
                _uploadingAskedNs = _askedNs;
                return;
            }

            // Asked for again it would be refused again, at every present: TrueHDR is given up for this device.
            _uploadsFail = true;
            Interlocked.Increment(ref _failures);
            Volatile.Write(ref _failure, $"its table could not be put on the GPU (VkResult {(int)result})");
            LayerLog.Buffer.Write(LogLevel.Warning, $"device {_state.Number}: the TrueHDR table could not be uploaded, VkResult {(int)result}: SDR is shown inside HDR instead");
        }

        Discard(prepared);
    }

    /// <summary>Hands an upload that was never submitted to the helper thread to destroy: 128 MiB are not given back at a present.</summary>
    private void Discard(Prepared prepared)
    {
        lock (_gate)
        {
            _toDispose.Add(prepared.Upload);
        }

        TableWorker.Wake();
    }

    private void Start()
    {
        var key = Unpack(_jobRequest);
        if ((_jobRequest & KeyMask) == Volatile.Read(ref _failed))
        {
            // Said already; trying again every time the settings come back to it would start the builder again and again.
            _job = Job.Idle;
            return;
        }

        _jobStartedNs = MonotonicClock.NowNs;
        _jobPath = TrueHdrTableCache.PathFor(LayerRuntime.Paths, key);
        if (_jobPath is null)
        {
            Fail("there is no cache directory (neither XDG_CACHE_HOME nor HOME is set)");
            return;
        }

        _jobBuilds = false;

        // Taken before the file is read: a file that cannot be used (built with an SDK that has since changed, say)
        // stays where it is until the builder puts a new one in its place, and is not to be taken for the new one.
        var ticks = WrittenTicks(_jobPath);
        TableFileStatus status;
        string? detail = null;
        if (ticks == 0)
        {
            // Nothing to read, so nothing to read it into yet. The staging memory is 64 MiB: made for every setting
            // a slider passes through, it would be made and destroyed many times a second while one is dragged.
            status = TableFileStatus.Missing;
            detail = "there is no such file";
        }
        else
        {
            status = TrueHdrTableFile.Read(_jobPath, key, StagingForJob(), out detail);
            if (status == TableFileStatus.Ok)
            {
                Publish("read from the cache");
                return;
            }
        }

        _jobUnusableTicks = ticks;
        _jobMissing = Describe(status, detail);
        if (LayerRuntime.TableBuilder is null)
        {
            Fail($"{key.FileName} is not in the cache ({_jobMissing}) and no nvhdr is beside the layer to build it: run nvhdr install");
            return;
        }

        if (_buildsFailed >= BuildsGivenUpAfter)
        {
            Fail($"{key.FileName} is not in the cache and {_buildsFailed} builds have come to nothing in this game: no more are started");
            return;
        }

        _job = Job.Settling;
    }

    private void StartBuilder()
    {
        if (MonotonicClock.NowNs - _jobStartedNs < SettleNs)
        {
            return;
        }

        var key = Unpack(_jobRequest);
        var builder = LayerRuntime.TableBuilder!;

        // What a build before this one left, so that only this build's failure is read.
        TrueHdrTableFile.ClearFailure(_jobPath!);
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        string[] arguments =
        [
            "build-table",
            "--peak", key.PeakNits.ToString(invariant),
            "--middle-grey", key.MiddleGrey.ToString(invariant),
            "--contrast", key.Contrast.ToString(invariant),
            "--saturation", key.Saturation.ToString(invariant),
            "--out", _jobPath!,
            "--detach",
        ];
        var error = NativeSpawn.Start(builder, arguments, out _builderProcess);
        if (error != 0)
        {
            Fail($"{builder} could not be started to build {key.FileName} (errno {error})");
            return;
        }

        _jobDeadlineNs = MonotonicClock.NowNs + LayerRuntime.BuilderTimeoutNs;
        _builderGoneNs = 0;
        _lockLookedNs = 0;
        _jobBuilds = true;
        _job = Job.Building;
        // A line holds 240 bytes: what happens first, the path (which may be long) on a line of its own.
        LayerLog.Buffer.Write(LogLevel.Info, $"device {_state.Number}: TrueHDR table {key.FileName} is not in the cache ({_jobMissing}): building it; SDR is shown inside HDR until it is ready");
        LayerLog.Buffer.Write(LogLevel.Info, $"device {_state.Number}: the builder is {builder}");
        LayerLog.Flush();
    }

    private void WatchBuilder()
    {
        int? exit = null;
        if (_builderProcess != 0 && NativeSpawn.TryReap(_builderProcess, out exit))
        {
            // The process that was started has gone; the one it started to do the work is not the game's child.
            _builderProcess = 0;
            _builderGoneNs = MonotonicClock.NowNs;
        }

        var key = Unpack(_jobRequest);
        var ticks = WrittenTicks(_jobPath!);
        if (ticks != 0 && ticks != _jobUnusableTicks)
        {
            // The builder renames a finished file into place, so a file that is there is whole; and it is not the
            // one that could not be used when the job began, which stays until then.
            var status = TrueHdrTableFile.Read(_jobPath!, key, StagingForJob(), out var detail);
            if (status == TableFileStatus.Ok)
            {
                Publish("built");
            }
            else
            {
                Fail($"the builder's file cannot be used ({Describe(status, detail)})");
            }

            return;
        }

        if (TrueHdrTableFile.ReadFailure(_jobPath!) is { } reason)
        {
            Fail($"the builder said: {reason}");
        }
        else if (exit is { } code && code != 0)
        {
            // It exits with 0 as soon as the work has been started in a process of its own; anything else and no work was.
            Fail(code < 0 ? "the builder was ended by a signal" : $"the builder exited with {code} and left no table");
        }
        else if (MonotonicClock.NowNs > _jobDeadlineNs)
        {
            Fail($"the builder had not finished after {LayerRuntime.BuilderTimeoutNs / 1_000_000} ms");
        }
        else if (_builderProcess == 0 && WorkerIsGone())
        {
            // It may have finished between the look at its files above and the look at its lock: the files once more.
            if (WrittenTicks(_jobPath!) == ticks && TrueHdrTableFile.ReadFailure(_jobPath!) is null)
            {
                Fail("the builder ended and left neither a table nor a reason: it may have crashed");
            }
        }
    }

    /// <summary>
    /// Whether the process that does the builder's work, which is nobody's child and has no exit code to read, has
    /// ended: it holds the table's lock from its first moments to its last, so a lock that can be taken some seconds
    /// after it was started is a lock it has let go of. NVIDIA's libraries end a process they cannot work in (the
    /// SDK in a container without <c>libcuda.so</c>, before the builder saw to that itself) without a word to anyone.
    /// </summary>
    private bool WorkerIsGone()
    {
        var now = MonotonicClock.NowNs;
        if (now - _builderGoneNs < WorkerGraceNs || now - _lockLookedNs < LockLookEveryNs)
        {
            return false;
        }

        _lockLookedNs = now;
        try
        {
            // Held for the length of this statement only; a builder that tries the lock meanwhile tries again in 20 ms.
            using var held = new FileStream(_jobPath! + TrueHdrTableFile.LockSuffix, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            // It never got as far as making its lock.
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Held, or not to be known: the deadline is what ends the wait then.
            return false;
        }
    }

    /// <summary>When the file at <paramref name="path"/> was last written, as ticks; 0 when there is no such file.</summary>
    private static long WrittenTicks(string path)
    {
        try
        {
            // A file that is not there is answered with the year 1601, not with an exception.
            var written = File.GetLastWriteTimeUtc(path);
            return written.Year < 1970 ? 0 : written.Ticks;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return 0;
        }
    }

    /// <summary>The builder's first process, if it has not been seen to end, goes to the helper thread's list of children to reap.</summary>
    private void HandOverBuilder()
    {
        if (_builderProcess != 0)
        {
            TableWorker.Adopt(_builderProcess);
            _builderProcess = 0;
        }
    }

    /// <summary>The staging memory of the job in hand, made when there is first a file to read into it.</summary>
    private Span<byte> StagingForJob()
    {
        _jobUpload ??= TableUpload.Create(_pipeline, FamilyOf(_jobRequest));
        return _jobUpload.Staging;
    }

    /// <summary>The table is in staging memory: recorded, and left where the next present finds it.</summary>
    private void Publish(string how)
    {
        var upload = _jobUpload!;
        upload.Record();
        _jobUpload = null;
        _job = Job.Idle;
        _buildsFailed = 0;
        HandOverBuilder();
        var key = Unpack(_jobRequest);
        LayerLog.Buffer.Write(LogLevel.Info, $"device {_state.Number}: TrueHDR table {key.FileName} {how} in {(MonotonicClock.NowNs - _jobStartedNs) / 1_000_000} ms; it goes to the GPU at the next present");
        LayerLog.Flush();

        // One prepared before it that no present took was never submitted.
        Interlocked.Exchange(ref _prepared, new Prepared(upload, _jobRequest))?.Upload.Dispose();
    }

    private void Fail(string reason)
    {
        Volatile.Write(ref _failure, reason);
        Volatile.Write(ref _failed, _jobRequest & KeyMask);
        if (Interlocked.Increment(ref _failures) <= FailuresLogged)
        {
            // Two lines, for a line holds 240 bytes and the reason may have a path in it.
            LayerLog.Buffer.Write(LogLevel.Warning, $"device {_state.Number}: no TrueHDR table for {Unpack(_jobRequest).FileName}: SDR is shown inside HDR instead");
            LayerLog.Buffer.Write(LogLevel.Warning, $"device {_state.Number}: {reason}");
            LayerLog.Flush();
        }

        if (_jobBuilds)
        {
            _jobBuilds = false;
            _buildsFailed++;
        }

        _job = Job.Idle;
        _jobUpload?.Dispose();
        _jobUpload = null;
        HandOverBuilder();
    }

    /// <summary>Gives up what the job in hand has made. A builder that was started is left to finish: its table is in the cache for next time.</summary>
    private void DropJob()
    {
        _jobUpload?.Dispose();
        _jobUpload = null;
        _job = Job.Idle;
        _jobBuilds = false;
        HandOverBuilder();
    }

    /// <summary>An upload ready to be submitted, and the request it answers.</summary>
    private sealed class Prepared(TableUpload upload, long request)
    {
        public TableUpload Upload { get; } = upload;

        public long Request { get; } = request;
    }
}

/// <summary>
/// The layer's one thread of its own, started when a device first wants a TrueHDR table and never before: games that
/// are not converted, or have TrueHDR switched off, get no thread. It serves every device's
/// <see cref="DeviceTables.Work"/> in turn, sleeping until a present wakes it, or briefly while a builder is running,
/// and ends when the last such device is destroyed.
/// </summary>
internal static class TableWorker
{
    /// <summary>How often a running builder's file is looked for.</summary>
    private const int BusyIntervalMs = 10;

    /// <summary>
    /// How often the thread looks round when nothing has woken it. Everything it does it is woken for; this is for
    /// the one thing it is not: a table before the one in use whose last swapchain was destroyed without a present.
    /// </summary>
    private const int IdleIntervalMs = 2000;

    private static readonly Lock Gate = new();
    private static readonly AutoResetEvent Signal = new(false);
    private static readonly List<int> Orphans = [];
    private static DeviceTables[] _devices = [];
    private static Thread? _thread;

    /// <summary>
    /// For tests that need to say when the helper's work happens: no thread is started, and the work is done when
    /// <see cref="RunOnce"/> is called. Set before the first device asks for a table.
    /// </summary>
    internal static bool Threadless { get; set; }

    /// <summary>Wakes the thread. From a present: no allocation, and the thread is not waited for.</summary>
    public static void Wake() => Signal.Set();

    public static void Register(DeviceTables tables)
    {
        lock (Gate)
        {
            _devices = [.. _devices, tables];
            if (_thread is null && !Threadless)
            {
                _thread = new Thread(Run) { IsBackground = true, Name = "nvhdr-tables" };
                _thread.Start();
            }
        }
    }

    public static void Unregister(DeviceTables tables)
    {
        lock (Gate)
        {
            _devices = [.. _devices.Where(d => !ReferenceEquals(d, tables))];
        }
    }

    /// <summary>A builder's first process whose device has gone or moved on: still this process's child, to be reaped when it ends.</summary>
    public static void Adopt(int processId)
    {
        lock (Gate)
        {
            Orphans.Add(processId);
        }
    }

    /// <summary>One round of every device's work. Returns true when something is being waited for, so the next round should be soon.</summary>
    internal static bool RunOnce()
    {
        var busy = false;
        foreach (var tables in Volatile.Read(ref _devices))
        {
            try
            {
                lock (tables.WorkLock)
                {
                    tables.Work();
                }

                busy |= tables.IsBusy;
            }
#pragma warning disable CA1031 // Nothing a table does may end the thread, or the game.
            catch (Exception)
#pragma warning restore CA1031
            {
            }
        }

        lock (Gate)
        {
            for (var i = Orphans.Count - 1; i >= 0; i--)
            {
                if (NativeSpawn.TryReap(Orphans[i], out _))
                {
                    Orphans.RemoveAt(i);
                }
            }

            busy |= Orphans.Count != 0;
        }

        return busy;
    }

    private static void Run()
    {
        while (true)
        {
            var busy = RunOnce();
            lock (Gate)
            {
                // The last device has gone and no builder is left to reap: the thread goes too, and the next device
                // that wants a table starts another.
                if (_devices.Length == 0 && Orphans.Count == 0)
                {
                    _thread = null;
                    return;
                }
            }

            Signal.WaitOne(busy ? BusyIntervalMs : IdleIntervalMs);
        }
    }
}
