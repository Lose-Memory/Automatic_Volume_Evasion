using System.Collections.Concurrent;
using System.Reflection;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace AutoVolume;

public sealed class AppSnapshot
{
    public string Key { get; init; } = "";
    public string Name { get; init; } = "";
    public float Level { get; init; }
    public float Volume { get; init; }
    public float Gain { get; init; } = 1f;
    public string State { get; init; } = "";
}

public sealed class EngineSnapshot
{
    public bool MicInUse { get; init; }
    public string? MicOwner { get; init; }
    public bool MicActive { get; init; }
    public float VideoLevel { get; init; }
    public bool VideoActive { get; init; }
    public bool Enabled { get; init; }
    public string? LastError { get; init; }
    public IReadOnlyList<AppSnapshot> Apps { get; init; } = [];
    public IReadOnlyDictionary<string, string> TargetStates { get; init; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, float> TargetVolumes { get; init; } = new Dictionary<string, float>();
}

/// <summary>
/// Owns every WASAPI object on one dedicated thread. Every 50 ms it reads levels, evaluates the
/// mic/video triggers, and either ducks a target's session volume or pauses it.
/// </summary>
public sealed class AudioEngine : IDisposable
{
    private const int TickMs = 50;
    private const float SilenceDb = -100f;

    /// <summary>暂停热键偶发没生效（日志里约 1%）：间隔 500 ms 重发，最多发送 PauseRetryMax 次（= 首次 + 重试 2 次）。</summary>
    private const int PauseRetryIntervalMs = 500;
    private const int PauseRetryMax = 3;

    /// <summary>恢复热键同样偶发没生效：按实际电平确认，未生效时间隔 500 ms 重发，最多发送 ResumeRetryMax 次。</summary>
    private const int ResumeRetryIntervalMs = 500;
    private const int ResumeRetryMax = 3;

    /// <summary>兜底快照间隔：正常情况下新会话靠通知事件到达，这个只用来修复漏掉的事件。</summary>
    private static readonly TimeSpan SnapshotInterval = TimeSpan.FromMinutes(10);

    private readonly SettingsStore _store;
    private readonly object _lock = new();
    private readonly Dictionary<string, AppEntry> _apps = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, string> _processNames = new();
    private readonly Dictionary<string, TargetRuntime> _runtime = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (bool Running, DateTime At)> _runningCache = new(StringComparer.OrdinalIgnoreCase);

    // 会话按实例 ID 跟踪，不再每次扫描重新枚举（每次 GetSessionEnumerator 会泄漏原生内存）。
    private readonly List<SessionRef> _renderSessions = [];
    private readonly List<SessionRef> _captureSessions = [];
    private readonly HashSet<string> _knownInstances = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<PendingSession> _pendingSessions = new();

    private static readonly ConstructorInfo? SessionCtor = typeof(AudioSessionControl)
        .GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
        .FirstOrDefault(c => c.GetParameters() is [{ ParameterType.Name: "IAudioSessionControl" }]);

    private Thread? _thread;
    private volatile bool _running;
    private volatile EngineSnapshot _snapshot = new();
    private string? _lastError;

    private MMDeviceEnumerator? _enumerator;
    private List<MMDevice> _renderDevices = [];
    private MMDevice? _defaultCapture;
    private List<MMDevice> _captureDevices = [];
    private string? _micOwner;

    private DateTime _lastSessionScan = DateTime.MinValue;
    private DateTime _lastCaptureScan = DateTime.MinValue;
    private DateTime _lastDeviceScan = DateTime.MinValue;
    private DateTime _lastSnapshot = DateTime.MinValue;
    private bool _deviceScanLogged;

    /// <summary>Benchmark mode: evaluate triggers but never touch any volume.</summary>
    public bool DryRun { get; set; }

    
    private long _scanCount, _captureCount;
    private double _scanTotalMs, _scanMaxMs, _captureTotalMs, _captureMaxMs;

    public string ScanStats()
    {
        static string Fmt(long n, double total, double max) => n == 0
            ? "无"
            : $"{n} 次, 平均 {total / n * 1000:0.0} µs, 最大 {max * 1000:0.0} µs, 合计 {total:0.0} ms";
        return $"输出会话扫描: {Fmt(_scanCount, _scanTotalMs, _scanMaxMs)}；" +
               $"采集会话扫描: {Fmt(_captureCount, _captureTotalMs, _captureMaxMs)}";
    }

    private readonly TriggerState _micState = new();
    private readonly TriggerState _videoState = new();

    
    private int _testCommand;
    private DateTime _testPauseUntil = DateTime.MinValue;

    /// <summary>0 = none, 1 = pause every target for 5 s, 2 = resume every target now.</summary>
    public int TestCommand
    {
        get => Volatile.Read(ref _testCommand);
        set => Volatile.Write(ref _testCommand, value);
    }

    public AudioEngine(SettingsStore store)
    {
        _store = store;
    }

    public EngineSnapshot Snapshot => _snapshot;

    public void Start()
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(Run) { IsBackground = true, Name = "AudioEngine" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;
        _thread?.Join(3000);
        _thread = null;
        ResetDevices();
    }

    private void Run()
    {
        Log.Write("音频引擎启动");
        var last = DateTime.UtcNow;

        while (_running)
        {
            var now = DateTime.UtcNow;
            var elapsedMs = (float)Math.Clamp((now - last).TotalMilliseconds, 1, 500);
            last = now;

            try
            {
                Tick(now, elapsedMs);
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                Log.Write($"引擎循环异常: {ex}");
                ResetDevices();
            }

            Thread.Sleep(TickMs);
        }

        RestoreVolumes();
        Log.Write("音频引擎停止");
    }

    private void Tick(DateTime now, float elapsedMs)
    {
        var settings = _store.Settings;

        EnsureDevices(now);
        DrainPendingSessions();

        // Sessions arrive through the session-created notification; this pass only drops the ones
        // that expired so the process list stays current.
        if ((now - _lastSessionScan).TotalMilliseconds >= 1000)
        {
            var sw = DryRun ? System.Diagnostics.Stopwatch.StartNew() : null;

            PruneSessions();
            if (sw != null)
            {
                sw.Stop();
                _scanCount++;
                _scanTotalMs += sw.Elapsed.TotalMilliseconds;
                _scanMaxMs = Math.Max(_scanMaxMs, sw.Elapsed.TotalMilliseconds);
            }

            _lastSessionScan = now;
        }

        // Capture state is read from the tracked sessions, so the mic trigger can run at the user's
        // configured rate (200 ms by default) without re-enumerating anything.
        if ((now - _lastCaptureScan).TotalMilliseconds >= settings.ScanMsCapture)
        {
            var sw = DryRun ? System.Diagnostics.Stopwatch.StartNew() : null;

            ScanCaptureSessions(settings);
            if (sw != null)
            {
                sw.Stop();
                _captureCount++;
                _captureTotalMs += sw.Elapsed.TotalMilliseconds;
                _captureMaxMs = Math.Max(_captureMaxMs, sw.Elapsed.TotalMilliseconds);
            }

            _lastCaptureScan = now;
        }

        ReadLevels();

        var videoDb = LinearToDb(VideoLevel(settings));

        var micWasActive = _micState.Active;
        var videoWasActive = _videoState.Active;
        Evaluate(_micState, settings.Mic, _micOwner != null ? 0f : SilenceDb, now);
        Evaluate(_videoState, settings.Video, videoDb, now);
        if (micWasActive != _micState.Active)
            Log.Write($"麦克风触发: {(_micState.Active ? "开" : "关")}（占用: {_micOwner ?? "无"}）");
        if (videoWasActive != _videoState.Active) Log.Write($"视频触发: {(_videoState.Active ? "开" : "关")} ({videoDb:0} dB)");

        var command = Interlocked.Exchange(ref _testCommand, 0);
        if (command == 1)
        {
            _testPauseUntil = now.AddSeconds(5);
            Log.Write("测试：暂停全部音乐目标");

            foreach (var target in settings.Targets)
            {
                if (!target.Enabled || target.Category != TargetCategory.Music) continue;
                var runtime = GetRuntime(target.Id);
                var playing = IsPlaying(target);
                Log.Write($"  {target.Name}: IsPlaying={playing}");

                if (playing && Pause(target)) runtime.PausedByUs = true;
                runtime.State = "测试暂停";
            }
        }
        else if (command == 2)
        {
            _testPauseUntil = DateTime.MinValue;
            Log.Write("测试：恢复全部目标");
        }
        else if (command == 3)
        {
            ResetTargetVolumes(settings);
        }
        else if (command == 4)
        {
            DumpSessions();
        }

        if (now < _testPauseUntil)
        {
            Publish(settings, videoDb);
            return;
        }

        foreach (var target in settings.Targets)
        {
            var runtime = GetRuntime(target.Id);
            ApplyTarget(target, runtime, settings, videoDb, elapsedMs, now);
        }

        Publish(settings, videoDb);
    }

    // ---- devices & sessions ----

    private void EnsureDevices(DateTime now)
    {
        if (_enumerator == null)
        {
            _enumerator = new MMDeviceEnumerator();
            _lastDeviceScan = DateTime.MinValue;
            _lastSnapshot = DateTime.MinValue;
        }

        if (now - _lastDeviceScan < TimeSpan.FromSeconds(30)) return;

        _lastDeviceScan = now;
        try
        {
            SyncDeviceSet(DataFlow.Render, isCapture: false);
            SyncDeviceSet(DataFlow.Capture, isCapture: true);

            _defaultCapture?.Dispose();
            _defaultCapture = _enumerator.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia)
                ? _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia)
                : null;

            if (!_deviceScanLogged)
            {
                _deviceScanLogged = true;
                Log.Write($"设备扫描: 输出 {_renderDevices.Count} 个, 录音 {_captureDevices.Count} 个, " +
                          $"默认录音 = {_defaultCapture?.FriendlyName ?? "无"}");
            }

            // 兜底：极少数情况下会话创建通知会丢，定期重取一次快照把漏掉的会话补上。
            // 单次快照会泄漏约 1–2 KB 原生内存，10 分钟一次可以忽略。
            if (now - _lastSnapshot >= SnapshotInterval)
            {
                _lastSnapshot = now;
                foreach (var device in _renderDevices) SnapshotSessions(device, isCapture: false);
                foreach (var device in _captureDevices) SnapshotSessions(device, isCapture: true);
            }
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            Log.Write($"扫描音频设备失败: {ex.Message}");
        }
    }

    /// <summary>按设备 ID 对齐设备列表：设备没变就复用旧对象，避免反复销毁/重建会话管理器。</summary>
    private void SyncDeviceSet(DataFlow flow, bool isCapture)
    {
        var current = isCapture ? _captureDevices : _renderDevices;
        var byId = new Dictionary<string, MMDevice>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in current) byId[device.ID] = device;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in _enumerator!.EnumerateAudioEndPoints(flow, DeviceState.Active))
        {
            string id;
            try { id = device.ID; }
            catch
            {
                device.Dispose();
                continue;
            }

            if (!seen.Add(id) || byId.ContainsKey(id))
            {
                device.Dispose();
                continue;
            }

            byId[id] = device;
            InitSessionSource(device, isCapture);
        }

        foreach (var id in byId.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            try { byId[id].Dispose(); } catch { }
            byId.Remove(id);
        }

        current.Clear();
        current.AddRange(byId.Values);
    }

    private void InitSessionSource(MMDevice device, bool isCapture)
    {
        try
        {
            var manager = device.AudioSessionManager;
            manager.OnSessionCreated += (_, session) => OnSessionCreated(session, isCapture);
            SnapshotSessions(device, isCapture);
        }
        catch (Exception ex)
        {
            Log.Write($"初始化会话来源失败: {ex.Message}");
        }
    }

    /// <summary>取一次会话快照并登记新会话。每次调用都会新建一个枚举器，所以只在初始化和兜底时用。</summary>
    private void SnapshotSessions(MMDevice device, bool isCapture)
    {
        try
        {
            var manager = device.AudioSessionManager;
            manager.RefreshSessions();
            var sessions = manager.Sessions;
            if (sessions == null) return;

            for (var i = 0; i < sessions.Count; i++)
                TrackSession(sessions[i], isCapture);
        }
        catch (Exception ex)
        {
            Log.Write($"会话快照失败: {ex.Message}");
        }
    }

    /// <summary>会话创建通知可能来自任意 COM 线程：先包装好，再交给引擎线程登记。</summary>
    private void OnSessionCreated(object session, bool isCapture)
    {
        try
        {
            if (SessionCtor?.Invoke([session]) is AudioSessionControl control)
                _pendingSessions.Enqueue(new PendingSession(control, isCapture));
        }
        catch (Exception ex)
        {
            Log.Write($"会话创建通知处理失败: {ex.Message}");
        }
    }

    private void DrainPendingSessions()
    {
        while (_pendingSessions.TryDequeue(out var pending))
            TrackSession(pending.Control, pending.IsCapture);
    }

    private void TrackSession(AudioSessionControl control, bool isCapture)
    {
        try
        {
            var pid = (int)control.GetProcessID;
            if (pid == 0 || pid == Environment.ProcessId) return;
            if (control.IsSystemSoundsSession) return;

            var instanceId = SafeInstanceId(control, pid);
            if (!_knownInstances.Add(instanceId)) return;

            var name = ResolveProcessName(pid);
            if (name == null)
            {
                _knownInstances.Remove(instanceId);
                return;
            }

            var session = new SessionRef(instanceId, control, pid, name);
            if (isCapture)
            {
                _captureSessions.Add(session);
                return;
            }

            _renderSessions.Add(session);
            var key = Normalize(name);
            if (!_apps.TryGetValue(key, out var app))
                _apps[key] = app = new AppEntry { Key = key, Name = name };
            app.Sessions.Add(session);
        }
        catch
        {
            // 读取属性时会话已经结束
        }
    }

    private void PruneSessions()
    {
        for (var i = _renderSessions.Count - 1; i >= 0; i--)
        {
            var session = _renderSessions[i];
            if (!IsExpired(session)) continue;
            _renderSessions.RemoveAt(i);
            _knownInstances.Remove(session.InstanceId);

            var key = Normalize(session.ProcessName);
            if (!_apps.TryGetValue(key, out var app)) continue;
            app.Sessions.Remove(session);
            if (app.Sessions.Count == 0) _apps.Remove(key);
        }

        for (var i = _captureSessions.Count - 1; i >= 0; i--)
        {
            var session = _captureSessions[i];
            if (!IsExpired(session)) continue;
            _captureSessions.RemoveAt(i);
            _knownInstances.Remove(session.InstanceId);
        }

        var livePids = new HashSet<int>();
        foreach (var session in _renderSessions) livePids.Add(session.Pid);
        foreach (var session in _captureSessions) livePids.Add(session.Pid);
        foreach (var pid in _processNames.Keys.Where(p => !livePids.Contains(p)).ToList())
            _processNames.Remove(pid);
    }

    private static bool IsExpired(SessionRef session)
    {
        try { return session.Control.State == AudioSessionState.AudioSessionStateExpired; }
        catch { return true; }
    }

    private void ResetDevices()
    {
        foreach (var device in _renderDevices)
        {
            try { device.Dispose(); } catch { }
        }
        _renderDevices = [];

        foreach (var device in _captureDevices)
        {
            try { device.Dispose(); } catch { }
        }
        _captureDevices = [];

        _defaultCapture?.Dispose();
        _defaultCapture = null;
        _enumerator?.Dispose();
        _enumerator = null;
        _lastDeviceScan = DateTime.MinValue;
        _lastSnapshot = DateTime.MinValue;
        _apps.Clear();
        _renderSessions.Clear();
        _captureSessions.Clear();
        _knownInstances.Clear();
    }

    private string? ResolveProcessName(int pid)
    {
        if (_processNames.TryGetValue(pid, out var cached)) return cached;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            var name = process.ProcessName;
            _processNames[pid] = name;
            return name;
        }
        catch
        {
            return null;
        }
    }

    private static string SafeInstanceId(AudioSessionControl session, int pid)
    {
        try { return session.GetSessionInstanceIdentifier; }
        catch { return $"{pid}|{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(session):X}"; }
    }

    private static string Normalize(string name) =>
        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;

    private static bool IsIgnoredCapture(string processName, string[] userIgnored)
    {
        var key = Normalize(processName.Trim());
        return MatchesAny(key, AppSettings.SystemIgnoredProcesses) || MatchesAny(key, userIgnored);
    }

    private static bool MatchesAny(string key, string[] names)
    {
        foreach (var entry in names)
        {
            if (string.Equals(Normalize(entry.Trim()), key, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    // ---- levels ----

    private void ReadLevels()
    {
        foreach (var app in _apps.Values)
        {
            var level = 0f;
            var active = false;
            foreach (var session in app.Sessions)
            {
                try
                {
                    level = MathF.Max(level, session.Control.AudioMeterInformation.MasterPeakValue);
                    if (session.Control.State == AudioSessionState.AudioSessionStateActive) active = true;
                }
                catch { }
            }
            app.Level = level;
            app.AnyActive = active;
        }
    }

    /// <summary>Video targets double as the trigger source: any of them producing audio counts as playback.</summary>
    private float VideoLevel(AppSettings settings)
    {
        var level = 0f;
        foreach (var target in settings.Targets)
        {
            if (target.Category != TargetCategory.Video) continue;
            foreach (var process in target.Processes)
            {
                if (_apps.TryGetValue(Normalize(process), out var app))
                    level = MathF.Max(level, app.Level);
            }
        }
        return level;
    }

    // ---- mic ----

    /// <summary>
    /// Detects microphone occupancy instead of level: a process that opens an active capture
    /// session on any recording device counts as "using the mic" (voice input, calls, recording).
    /// </summary>
    private void ScanCaptureSessions(AppSettings settings)
    {
        string? owner = null;

        foreach (var session in _captureSessions)
        {
            try
            {
                if (session.Control.State != AudioSessionState.AudioSessionStateActive) continue;
                if (IsIgnoredCapture(session.ProcessName, settings.IgnoredCaptureProcesses)) continue;

                owner = session.ProcessName;
                break;
            }
            catch
            {
                // 会话结束了，等下一次清理把它去掉
            }
        }

        if (owner == _micOwner) return;

        _micOwner = owner;
        Log.Write(owner == null ? "麦克风空闲" : $"麦克风被占用: {owner}");
    }

    // ---- triggers ----

    private sealed class TriggerState
    {
        public bool Active;
        public DateTime AboveSince = DateTime.MinValue;
        public DateTime LastAbove = DateTime.MinValue;
    }

    private static void Evaluate(TriggerState state, TriggerSettings cfg, float levelDb, DateTime now)
    {
        if (!cfg.Enabled)
        {
            state.Active = false;
            state.AboveSince = DateTime.MinValue;
            return;
        }

        if (levelDb >= cfg.ThresholdDb)
        {
            if (state.AboveSince == DateTime.MinValue) state.AboveSince = now;
            state.LastAbove = now;
        }

        if (!state.Active)
        {
            if (state.AboveSince != DateTime.MinValue &&
                (now - state.AboveSince).TotalMilliseconds >= cfg.SustainMs)
                state.Active = true;
        }
        else if ((now - state.LastAbove).TotalMilliseconds >= cfg.HoldMs)
        {
            state.Active = false;
            state.AboveSince = DateTime.MinValue;
        }
    }

    // ---- targets ----

    private sealed class TargetRuntime
    {
        public float Gain = 1f;
        public bool PausedByUs;
        public int PauseAttempts;
        public DateTime LastPauseSentAt = DateTime.MinValue;
        public int ResumeAttempts;
        public DateTime LastResumeSentAt = DateTime.MinValue;
        public string State = "";
        public string Coarse = "";
    }

    private TargetRuntime GetRuntime(string id)
    {
        if (!_runtime.TryGetValue(id, out var runtime))
            _runtime[id] = runtime = new TargetRuntime();
        return runtime;
    }

    private void ApplyTarget(TargetSettings target, TargetRuntime runtime, AppSettings settings,
        float videoDb, float elapsedMs, DateTime now)
    {
        if (DryRun) return;

        if (!settings.Enabled || !target.Enabled)
        {
            if (runtime.PausedByUs) TryResume(target, runtime, now);
            runtime.PauseAttempts = 0;
            runtime.Gain = 1f;
            runtime.State = "已禁用";
            ApplyVolume(target, 1f);
            return;
        }

        var wantPause = false;
        var duckTo = 1f;
        var ducking = false;

        if (_micState.Active && target.OnMic != TargetAction.None)
        {
            if (target.OnMic == TargetAction.Pause) wantPause = true;
            else { ducking = true; duckTo = MathF.Min(duckTo, (float)target.OnMicDuckTo); }
        }

        // 视频类目标就是触发源本身，视频播放不压低它们。
        if (target.Category == TargetCategory.Music && _videoState.Active && target.OnVideo != TargetAction.None)
        {
            if (target.OnVideo == TargetAction.Pause) wantPause = true;
            else { ducking = true; duckTo = MathF.Min(duckTo, (float)target.OnVideoDuckTo); }
        }

        if (wantPause)
        {
            runtime.Gain = 1f;
            runtime.ResumeAttempts = 0; // 新一轮暂停开始，恢复重试计数清零

            // 状态按实际检测显示（进程是否运行 + 电平是否高于静音），而不是相信
            // "我们发过暂停热键"这个标记——用户可能手动恢复播放，或热键没落到酷狗上。
            var running = IsRunning(target);
            var playing = running && IsPlaying(target);
            if (!running)
            {
                runtime.PausedByUs = false; // 进程都不在了，这个标记不可能成立
                runtime.PauseAttempts = 0;
            }
            else if (!playing)
            {
                // 已暂停（热键生效或用户自己暂停），本轮触发期间不再重发。
                runtime.PauseAttempts = PauseRetryMax;
            }
            else if (!runtime.PausedByUs)
            {
                if (Pause(target))
                {
                    runtime.PausedByUs = true;
                    runtime.LastPauseSentAt = now;
                    runtime.PauseAttempts = 1;
                }
            }
            else if (ShouldRetryPause(runtime, now) && Pause(target))
            {
                runtime.LastPauseSentAt = now;
                runtime.PauseAttempts++;
            }

            runtime.State = !running ? "未启动"
                : playing ? (runtime.PausedByUs ? "播放中" : "暂停失败")
                : "已暂停";
            var pauseCoarse = runtime.State;
            if (pauseCoarse != runtime.Coarse)
            {
                Log.Write($"{target.Name}: {pauseCoarse}");
                runtime.Coarse = pauseCoarse;
            }
            ApplyVolume(target, 1f);
            return;
        }

        if (runtime.PausedByUs) TryResume(target, runtime, now);
        runtime.PauseAttempts = 0;

        var goal = ducking ? Math.Clamp(duckTo, 0f, 1f) : 1f;
        var timeMs = goal < runtime.Gain ? target.AttackMs : target.ReleaseMs;
        var coefficient = timeMs <= 0 ? 1f : 1f - MathF.Exp(-elapsedMs / timeMs);
        runtime.Gain += (goal - runtime.Gain) * coefficient;
        if (MathF.Abs(runtime.Gain - goal) < 0.002f) runtime.Gain = goal;

        if (target.Category == TargetCategory.Music)
        {
            // 音乐目标：实际播放状态优先于压低显示——手动暂停也显示「已暂停」。
            var running = IsRunning(target);
            var playing = running && IsPlaying(target);
            runtime.State = !running ? "未启动"
                : !playing ? "已暂停"
                : runtime.Gain < 0.999f ? $"压低到 {runtime.Gain * 100:0}%"
                : (ducking ? "压低中" : "正常");
        }
        else
        {
            runtime.State = runtime.Gain < 0.999f
                ? $"压低到 {runtime.Gain * 100:0}%"
                : (ducking ? "压低中" : "正常");
        }

        ApplyVolume(target, runtime.Gain);

        var coarse = runtime.Gain < 0.999f ? "压低" : "正常";
        if (coarse != runtime.Coarse)
        {
            Log.Write($"{target.Name}: {coarse}{DescribeVolume(target)}");
            runtime.Coarse = coarse;
        }
    }

    private void DumpSessions()
    {
        Log.Write("=== 录音设备 ===");
        try
        {
            if (_enumerator != null)
            {
                var defaultId = _defaultCapture?.ID ?? "";
                foreach (var device in _enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
                {
                    using (device)
                        Log.Write($"  {(device.ID == defaultId ? "[默认] " : "       ")}{device.FriendlyName}");
                }
            }
        }
        catch (Exception ex)
        {
            Log.Write($"  枚举录音设备失败: {ex.Message}");
        }

        Log.Write("=== 录音会话 ===");
        foreach (var session in _captureSessions)
        {
            try
            {
                Log.Write($"  {session.ProcessName} (PID {session.Pid}): {session.Control.State}");
            }
            catch { }
        }

        Log.Write("=== 会话转储 ===");
        foreach (var app in _apps.Values.OrderBy(a => a.Key))
        {
            foreach (var session in app.Sessions)
            {
                try
                {
                    Log.Write($"  {app.Name}: state={session.Control.State}, " +
                              $"peak={LinearToDb(session.Control.AudioMeterInformation.MasterPeakValue):0} dB, " +
                              $"volume={session.Control.SimpleAudioVolume.Volume * 100:0}%");
                }
                catch (Exception ex)
                {
                    Log.Write($"  {app.Name}: 读取失败 {ex.Message}");
                }
            }
        }
        Log.Write("=== 转储结束 ===");
    }

    private void ResetTargetVolumes(AppSettings settings)
    {
        foreach (var target in settings.Targets)
        {
            foreach (var process in target.Processes)
            {
                var key = Normalize(process);
                if (!_apps.TryGetValue(key, out var app)) continue;

                foreach (var session in app.Sessions)
                {
                    try
                    {
                        session.Control.SimpleAudioVolume.Volume = 1f;
                        session.Base = 1f;
                        session.Applied = 1f;
                    }
                    catch { }
                }

                SaveVolume(key, 1f);
            }
        }

        Log.Write("已把目标应用音量重置为 100%");
    }

    private void SaveVolume(string key, float volume)
    {
        _store.Settings.AppVolumes[key] = Math.Clamp(volume, 0f, 1f);
        _store.SaveSoon();
    }

    private void RestoreVolumes()
    {
        foreach (var app in _apps.Values)
        {
            foreach (var session in app.Sessions)
            {
                try
                {
                    if (session.Base >= 0f)
                        session.Control.SimpleAudioVolume.Volume = session.Base;
                }
                catch { }
            }
        }
    }

    private string DescribeVolume(TargetSettings target)
{
        foreach (var process in target.Processes)
        {
            if (!_apps.TryGetValue(Normalize(process), out var app) || app.Sessions.Count == 0) continue;
            try
            {
                var volume = app.Sessions[0].Control.SimpleAudioVolume.Volume;
                return $"（当前音量 {volume * 100:0}%）";
            }
            catch { }
        }
        return "（未找到会话）";
    }

    private void ApplyVolume(TargetSettings target, float gain)
    {
        foreach (var process in target.Processes)
        {
            var key = Normalize(process);
            if (!_apps.TryGetValue(key, out var app)) continue;

            foreach (var session in app.Sessions)
            {
                try
                {
                    var control = session.Control;
                    var volume = control.SimpleAudioVolume.Volume;

                    if (session.Base < 0f)
                    {
                        if (_store.Settings.AppVolumes.TryGetValue(key, out var saved) && saved > 0.001f)
                        {
                            // Restore the user's level so a duck left behind by a crash does not stick.
                            session.Base = saved;
                            session.Applied = saved;
                            if (MathF.Abs(volume - saved) > 0.005f)
                            {
                                control.SimpleAudioVolume.Volume = saved;
                                volume = saved;
                            }
                        }
                        else
                        {
                            session.Base = volume;
                            session.Applied = volume;
                            SaveVolume(key, volume);
                        }
                    }

                    if (gain > 0.999f)
                    {
                        if (session.Applied >= 0f && MathF.Abs(volume - session.Applied) > 0.02f)
                        {
                            // 用户自己拧了音量条，把它当成新的基准
                            session.Base = volume;
                            SaveVolume(key, volume);
                        }
                        else if (MathF.Abs(volume - session.Base) > 0.0005f)
                        {
                            // 回升过程写下的最后一格是 99.x%，要显式补回用户原来的音量
                            control.SimpleAudioVolume.Volume = session.Base;
                            volume = session.Base;
                        }

                        session.Applied = volume;
                    }
                    else
                    {
                        if (session.Applied >= 0f && MathF.Abs(volume - session.Applied) > 0.02f)
                            session.Base = Math.Clamp(volume / gain, 0f, 1f);

                        var effective = Math.Clamp(session.Base * gain, 0f, 1f);
                        if (MathF.Abs(volume - effective) > 0.002f)
                            control.SimpleAudioVolume.Volume = effective;
                        session.Applied = effective;
                    }
                }
                catch
                {
                    // Session went away.
                }
            }
        }
    }

    // ---- pause / resume ----

    /// <summary>目标进程确实在运行（不带 .exe 的进程名）。带 500 ms 缓存，避免每个 tick 全量枚举进程。</summary>
    private bool IsRunning(TargetSettings target)
    {
        var now = DateTime.UtcNow;
        if (_runningCache.TryGetValue(target.Id, out var cached) && now - cached.At < TimeSpan.FromMilliseconds(500))
            return cached.Running;

        var running = false;
        foreach (var process in target.Processes)
        {
            var procs = System.Diagnostics.Process.GetProcessesByName(Normalize(process));
            try
            {
                if (procs.Length > 0)
                {
                    running = true;
                    break;
                }
            }
            finally
            {
                foreach (var p in procs) p.Dispose();
            }
        }
        _runningCache[target.Id] = (running, now);
        return running;
    }

    /// <summary>A player keeps its session "active" for a while after pausing, so trust the meter.</summary>
    private bool IsPlaying(TargetSettings target)
    {
        foreach (var process in target.Processes)
        {
            if (_apps.TryGetValue(Normalize(process), out var app) && app.Level > 0.003f)
                return true;
        }
        return false;
    }

    /// <summary>首次发送失败后，触发保持期间隔 PauseRetryIntervalMs 重发，最多 PauseRetryMax 次。</summary>
    private static bool ShouldRetryPause(TargetRuntime runtime, DateTime now) =>
        runtime.PauseAttempts < PauseRetryMax &&
        (now - runtime.LastPauseSentAt).TotalMilliseconds >= PauseRetryIntervalMs;

    private bool Pause(TargetSettings target)
    {
        Log.Write($"{target.Name}: 发送暂停热键 {target.PauseHotkey}");
        return MediaControl.SendHotkey(target.PauseHotkey);
    }

    /// <summary>
    /// 触发结束后恢复播放。热键是切换键，发出不代表生效：按实际电平确认已恢复前一直保留 PausedByUs，
    /// 未生效时间隔 ResumeRetryIntervalMs 重发，最多 ResumeRetryMax 次。
    /// </summary>
    private void TryResume(TargetSettings target, TargetRuntime runtime, DateTime now)
    {
        // 进程不在就把热键射给焦点窗口了，直接跳过。
        if (!IsRunning(target))
        {
            runtime.PausedByUs = false;
            runtime.ResumeAttempts = 0;
            Log.Write($"{target.Name}: 进程不在运行，跳过恢复");
            return;
        }

        // The hotkey is a toggle: only send it while the app is actually paused.
        if (IsPlaying(target))
        {
            Log.Write(runtime.ResumeAttempts > 0
                ? $"{target.Name}: 已恢复播放"
                : $"{target.Name}: 已在播放，跳过恢复");
            runtime.PausedByUs = false;
            runtime.ResumeAttempts = 0;
            return;
        }

        if (runtime.ResumeAttempts >= ResumeRetryMax) return;
        if (runtime.ResumeAttempts > 0 &&
            (now - runtime.LastResumeSentAt).TotalMilliseconds < ResumeRetryIntervalMs) return;

        Log.Write(runtime.ResumeAttempts == 0
            ? $"{target.Name}: 发送恢复热键"
            : $"{target.Name}: 恢复热键未生效，重发（第 {runtime.ResumeAttempts + 1} 次）");
        if (MediaControl.SendHotkey(target.PauseHotkey))
        {
            runtime.ResumeAttempts++;
            runtime.LastResumeSentAt = now;
        }
    }

    // ---- snapshot ----

    private void Publish(AppSettings settings, float videoDb)
    {
        var apps = new List<AppSnapshot>();
        foreach (var app in _apps.Values.OrderBy(a => a.Key))
        {
            float volume = 0;
            try { volume = app.Sessions.Count > 0 ? app.Sessions[0].Control.SimpleAudioVolume.Volume : 0; } catch { }
            apps.Add(new AppSnapshot
            {
                Key = app.Key,
                Name = app.Name,
                Level = app.Level,
                Volume = volume,
                Gain = app.Sessions.Count > 0 ? app.Sessions[0].Applied : 1f,
                State = app.AnyActive ? "播放中" : "静默",
            });
        }

        var states = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var volumes = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);

        foreach (var target in settings.Targets)
        {
            states[target.Id] = GetRuntime(target.Id).State;

            var volume = 0f;
            foreach (var process in target.Processes)
            {
                if (!_apps.TryGetValue(Normalize(process), out var app)) continue;
                foreach (var session in app.Sessions)
                {
                    try { volume = MathF.Max(volume, session.Control.SimpleAudioVolume.Volume); }
                    catch { }
                }
            }
            volumes[target.Id] = volume;
        }

        _snapshot = new EngineSnapshot
        {
            MicInUse = _micOwner != null,
            MicOwner = _micOwner,
            MicActive = _micState.Active,
            VideoLevel = videoDb,
            VideoActive = _videoState.Active,
            Enabled = settings.Enabled,
            LastError = _lastError,
            Apps = apps,
            TargetStates = states,
            TargetVolumes = volumes,
        };
    }

    private static float LinearToDb(float linear) =>
        linear <= 0.00001f ? SilenceDb : 20f * MathF.Log10(linear);

    public void Dispose()
    {
        Stop();
        ResetDevices();
    }

    private sealed class SessionRef
    {
        public SessionRef(string instanceId, AudioSessionControl control, int pid, string processName)
        {
            InstanceId = instanceId;
            Control = control;
            Pid = pid;
            ProcessName = processName;
        }

        public string InstanceId { get; }
        public AudioSessionControl Control { get; }
        public int Pid { get; }
        public string ProcessName { get; }
        public float Base { get; set; } = -1f;
        public float Applied { get; set; } = -1f;
    }

    private readonly record struct PendingSession(AudioSessionControl Control, bool IsCapture);

    private sealed class AppEntry
    {
        public required string Key { get; init; }
        public string Name { get; set; } = "";
        public List<SessionRef> Sessions { get; set; } = [];
        public float Level { get; set; }
        public bool AnyActive { get; set; }
    }
}