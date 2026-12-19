using Tracker.Core;
using Tracker.DebugHost.Tracking;

namespace Tracker.DebugHost.Vision;

/// <summary>録画の開始・最終書き込みと設定変更を、先に受け付けた操作が終わるまで排他にします。</summary>
public sealed class VisionPacketCaptureRuntimeControl : ITrackerProfileSwitchAdmission
{
    private readonly Lock gate = new();
    private readonly bool allowEnable;
    private Phase phase;
    private int pendingChanges;
    private bool settingsNeedRecovery;
    private bool writeFailed;
    private long recordingEpoch;

    private enum Phase { Off, Recording, Closing, CloseFailed }

    /// <summary>録画の初期状態と、この環境で開始できるかを指定します。</summary>
    public VisionPacketCaptureRuntimeControl(bool initialEnabled, bool allowEnable = true)
    {
        this.allowEnable = allowEnable;
        phase = initialEnabled && allowEnable ? Phase.Recording : Phase.Off;
    }

    /// <summary>この環境で録画を開始できるかを取得します。</summary>
    public bool CanEnable => allowEnable;

    /// <summary>書き込み側が新しい記録を受け付ける間だけ真です。</summary>
    public bool Enabled { get { lock (gate) return phase == Phase.Recording; } }

    /// <summary>現在受け付けている録画を識別し、録画外では null を返します。</summary>
    internal long? RecordingEpoch { get { lock (gate) return phase == Phase.Recording ? recordingEpoch : null; } }

    /// <summary>設定変更の途中で失敗し、再適用を確認するまで録画を始められない状態です。</summary>
    internal bool SettingsNeedRecovery { get { lock (gate) return settingsNeedRecovery; } }

    /// <summary>最終書き込みでハンドルを閉じられても、記録内容に失敗があったことは次回開始まで保持します。</summary>
    internal bool HasWriteFailure { get { lock (gate) return writeFailed; } }

    /// <summary>各ライターで発生した保存失敗を、録画の排他状態とは別に記録します。</summary>
    internal void RecordWriteFailure()
    {
        lock (gate)
        {
            if (phase != Phase.Off)
                writeFailed = true;
        }
    }

    /// <summary>最終書き込みに失敗し、停止の再実行が必要かを取得します。</summary>
    internal bool NeedsStopRetry { get { lock (gate) return phase == Phase.CloseFailed; } }

    /// <summary>設定変更が待機中または反映中なら、待たずに録画開始を拒否します。</summary>
    public bool TryStart()
    {
        lock (gate)
        {
            if (!allowEnable || phase != Phase.Off || pendingChanges != 0 || settingsNeedRecovery)
                return false;
            recordingEpoch++;
            writeFailed = false;
            phase = Phase.Recording;
            return true;
        }
    }

    /// <summary>新規書き込みを止め、すべての最終書き込みが成功した後だけ設定受付を再開します。</summary>
    public bool TryStop(Action finishWriting)
    {
        ArgumentNullException.ThrowIfNull(finishWriting);
        lock (gate)
        {
            if (phase == Phase.Off)
                return true;
            if (phase == Phase.Closing)
                return false;
            phase = Phase.Closing;
        }

        try
        {
            finishWriting();
        }
        catch
        {
            lock (gate)
            {
                phase = Phase.CloseFailed;
                writeFailed = true;
            }
            throw;
        }

        lock (gate) phase = Phase.Off;
        return true;
    }

    /// <summary>録画開始前に受理した設定だけに、適用または破棄まで有効な予約を発行します。</summary>
    public ITrackerProfileSwitchPermit? TryReserveProfileChange()
    {
        lock (gate)
        {
            if (phase != Phase.Off)
                return null;
            pendingChanges++;
            return new ProfileChangePermit(this);
        }
    }

    private sealed class ProfileChangePermit(VisionPacketCaptureRuntimeControl owner) : ITrackerProfileSwitchPermit
    {
        private bool released;

        public bool CanApply { get { lock (owner.gate) return !released && owner.phase == Phase.Off; } }

        public void RecordApplicationResult(bool completed)
        {
            lock (owner.gate) owner.settingsNeedRecovery = !completed;
        }

        public void Dispose()
        {
            lock (owner.gate)
            {
                if (released) return;
                released = true;
                owner.pendingChanges--;
            }
        }
    }
}
