using Tracker.Core;
using Tracker.DebugHost.Tracking;

namespace Tracker.DebugHost.Vision;

/// <summary>保存と、未確定のまま終了した操作を区別する直近の停止結果です。</summary>
public enum CaptureStopOutcome
{
    /// <summary>まだ停止していません。</summary>
    None,
    /// <summary>内容を検査し、完成ファイルを公開しました。</summary>
    Saved,
    /// <summary>同じ録画の確定をもう一度試せます。</summary>
    RetryPossible,
    /// <summary>録画の内容を確定できず、保存は行いません。</summary>
    CannotSave,
    /// <summary>操作者が未保存のまま前回の録画を終了しました。</summary>
    EndedWithoutSaving
}

/// <summary>表示時の世代に対して受け付ける録画操作。</summary>
internal enum CaptureAction { Start, Stop, RetrySave, EndWithoutSaving, StartAfterUnsaved }

/// <summary>設定変更または設定の回復待ちで録画を開始できない理由。</summary>
internal enum CaptureStartBlock { None, SettingsPending, SettingsNeedRecovery }

/// <summary>一つの表示時点に対する録画の操作候補。</summary>
/// <param name="Version">表示時点の世代。古い操作の再送を拒否します。</param>
/// <param name="Primary">主要な操作。操作できなければ null。</param>
/// <param name="CanEndWithoutSaving">未保存のまま前回の操作を終了できるか。</param>
/// <param name="StartBlock">開始できない場合の設定側の理由。</param>
internal readonly record struct CaptureActions(long Version, CaptureAction? Primary, bool CanEndWithoutSaving,
    CaptureStartBlock StartBlock);

/// <summary>録画の開始・最終書き込みと設定変更を、先に受け付けた操作が終わるまで排他にします。</summary>
public sealed class VisionPacketCaptureRuntimeControl : ITrackerProfileSwitchAdmission
{
    private readonly Lock gate = new();
    private readonly bool allowEnable;
    private readonly Action<bool>? changeCapture;
    private readonly Action? endWithoutSaving;
    /// <summary>未保存または操作失敗の理由を表示します。</summary>
    /// <value>直近の録画操作や保存に失敗した理由。理由を保持していない場合は <see langword="null"/>。</value>
    public string? LastError { get; private set; }
    /// <summary>保存完了と、ファイルを未確定のまま残した操作を区別します。</summary>
    /// <value>正常保存は Saved のみです。</value>
    public CaptureStopOutcome LastStopOutcome { get; private set; }
    private Phase phase;
    private int pendingChanges;
    private bool settingsNeedRecovery;
    private bool writeFailed;
    private long recordingEpoch;
    private long actionVersion;

    private enum Phase { Off, Starting, Recording, Closing, CloseFailed, CannotSave }

    /// <summary>録画の初期状態と、書き込み先の開始・確定・未保存終了を接続します。</summary>
    /// <param name="initialEnabled">真なら初期化時に新しい録画を開始します。</param>
    /// <param name="allowEnable">再生専用など、録画を許可しない環境では偽。</param>
    /// <param name="changeCapture">真で新規録画、偽でその録画の確定を行う処理。</param>
    /// <param name="endWithoutSaving">前回の失敗を保存扱いにせず終了する処理。</param>
    public VisionPacketCaptureRuntimeControl(bool initialEnabled, bool allowEnable = true, Action<bool>? changeCapture = null, Action? endWithoutSaving = null)
    {
        this.allowEnable = allowEnable;
        this.changeCapture = changeCapture;
        this.endWithoutSaving = endWithoutSaving;
        if (initialEnabled && allowEnable) SetEnabled(true);
    }

    /// <summary>新規録画の開始、または現在の録画を実際に確定する停止を要求します。</summary>
    /// <param name="value">真は未保存分のない状態で録画を開始、偽は停止または再確定。</param>
    /// <returns>開始／保存が成功した場合だけ真。対象なしの停止を含め失敗は偽。</returns>
    public bool SetEnabled(bool value) => value
        ? Start(replacing: false, acceptAlreadyRecording: true)
        : RequestSave();

    /// <summary>失敗した録画を保存済みにせずに終了し、設定変更を再開します。</summary>
    /// <returns>未確定のまま終了した場合は真。正常保存を意味しません。</returns>
    public bool EndWithoutSaving() => EndWithoutSaving(expectedVersion: null);

    private bool EndWithoutSaving(long? expectedVersion)
    {
        Phase failed;
        lock (gate)
        {
            if (!MatchesVersion(expectedVersion) || endWithoutSaving is null ||
                phase is not (Phase.CloseFailed or Phase.CannotSave)) return false;
            failed = phase;
            ChangePhase(Phase.Closing);
        }
        try { endWithoutSaving(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            lock (gate) { ChangePhase(failed); LastError = ex.Message; }
            return false;
        }
        lock (gate)
        {
            LastStopOutcome = CaptureStopOutcome.EndedWithoutSaving;
            LastError = null;
            ChangePhase(Phase.Off);
        }
        return true;
    }

    /// <summary>この環境で録画を開始できるかを取得します。</summary>
    /// <value>録画を許可する環境なら <see langword="true"/>。設定変更との競合や未保存の録画の有無は含みません。</value>
    public bool CanEnable => allowEnable;

    /// <summary>書き込み側が新しい記録を受け付ける間だけ真です。</summary>
    /// <value>録画中だけ <see langword="true"/>。開始・停止の途中や保存失敗時は <see langword="false"/>。</value>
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

    /// <summary>表示する操作と、その操作が属する時点を同時に取得します。</summary>
    /// <returns>その表示時点で選べる操作と世代。</returns>
    internal CaptureActions GetActions()
    {
        lock (gate)
        {
            var startBlock = allowEnable && phase == Phase.Off ? SettingsBlockUnderLock : CaptureStartBlock.None;
            CaptureAction? primary = phase switch
            {
                Phase.Off when allowEnable && startBlock == CaptureStartBlock.None => CaptureAction.Start,
                Phase.Recording => CaptureAction.Stop,
                Phase.CloseFailed => CaptureAction.RetrySave,
                Phase.CannotSave when allowEnable => CaptureAction.StartAfterUnsaved,
                _ => null
            };
            return new(actionVersion, primary,
                endWithoutSaving is not null && phase is (Phase.CloseFailed or Phase.CannotSave), startBlock);
        }
    }

    /// <summary>画面で選んだ操作を、その表示がまだ有効な場合だけ受け付けます。</summary>
    /// <param name="action">表示された操作。</param>
    /// <param name="version">操作を表示した時点の世代。</param>
    /// <returns>同じ表示世代で操作が成功した場合は真。</returns>
    internal bool ApplyAction(CaptureAction action, long version) => action switch
    {
        CaptureAction.Start => Start(replacing: false, acceptAlreadyRecording: false, expectedVersion: version),
        CaptureAction.Stop => RequestSave(Phase.Recording, version),
        CaptureAction.RetrySave => RequestSave(Phase.CloseFailed, version),
        CaptureAction.EndWithoutSaving => EndWithoutSaving(version),
        CaptureAction.StartAfterUnsaved => Start(replacing: true, acceptAlreadyRecording: false, expectedVersion: version),
        _ => false
    };

    /// <summary>設定変更が待機中または反映中なら、待たずに録画開始を拒否します。</summary>
    /// <returns>新しい録画を開始した場合は <see langword="true"/>。既に録画中、開始できない状態、または開始処理に失敗した場合は <see langword="false"/>。</returns>
    public bool TryStart() => Start(replacing: false, acceptAlreadyRecording: false);

    private bool Start(bool replacing, bool acceptAlreadyRecording, long? expectedVersion = null)
    {
        lock (gate)
        {
            if (!MatchesVersion(expectedVersion)) return false;
            if (!replacing && phase == Phase.Recording) return acceptAlreadyRecording;
            if (!allowEnable || phase != (replacing ? Phase.CannotSave : Phase.Off) ||
                SettingsBlockUnderLock != CaptureStartBlock.None)
                return false;
            ChangePhase(Phase.Starting);
        }
        try { changeCapture?.Invoke(true); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            lock (gate) { LastError = ex.Message; ChangePhase(replacing ? Phase.CannotSave : Phase.Off); }
            return false;
        }
        lock (gate)
        {
            if (replacing) LastStopOutcome = CaptureStopOutcome.EndedWithoutSaving;
            LastError = null;
            recordingEpoch++;
            writeFailed = false;
            ChangePhase(Phase.Recording);
        }
        return true;
    }

    /// <summary>新規書き込みを止め、すべての最終書き込みが成功した後だけ設定受付を再開します。</summary>
    /// <param name="finishWriting">確定処理の直前に最終書き込みを行う処理。</param>
    /// <returns>すでに停止済みか、今回の保存が完了した場合は真。</returns>
    internal bool TryStop(Action finishWriting) => Stop(() =>
    {
        finishWriting();
        changeCapture?.Invoke(false);
    }, acceptIdle: true);

    private bool RequestSave(Phase? expectedPhase = null, long? expectedVersion = null)
    {
        try { return Stop(() => changeCapture?.Invoke(false), false, expectedPhase, expectedVersion); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
    }

    private bool Stop(Action finishWriting, bool acceptIdle, Phase? expectedPhase = null, long? expectedVersion = null)
    {
        ArgumentNullException.ThrowIfNull(finishWriting);
        lock (gate)
        {
            if (!MatchesVersion(expectedVersion) || (expectedPhase is { } required && phase != required))
                return false;
            if (phase == Phase.Off)
                return acceptIdle;
            if (phase is not (Phase.Recording or Phase.CloseFailed))
                return false;
            ChangePhase(Phase.Closing);
        }

        try
        {
            finishWriting();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            lock (gate)
            {
                bool terminal = ex is InvalidDataException;
                ChangePhase(terminal ? Phase.CannotSave : Phase.CloseFailed);
                LastError = ex.Message;
                LastStopOutcome = terminal ? CaptureStopOutcome.CannotSave : CaptureStopOutcome.RetryPossible;
                writeFailed = true;
            }
            throw;
        }

        lock (gate) { ChangePhase(Phase.Off); LastStopOutcome = CaptureStopOutcome.Saved; LastError = null; }
        return true;
    }

    // 画面の表示と実際の開始判定は、同じロック下で同じ設定状態を使う。
    private CaptureStartBlock SettingsBlockUnderLock => pendingChanges != 0 ? CaptureStartBlock.SettingsPending
        : settingsNeedRecovery ? CaptureStartBlock.SettingsNeedRecovery : CaptureStartBlock.None;

    // gate の下で世代を照合・更新する。状態名が同じでも前回の操作を再適用しない。
    private bool MatchesVersion(long? expected) => expected is null || actionVersion == expected;

    private void ChangePhase(Phase next)
    {
        phase = next;
        actionVersion++;
    }

    /// <summary>録画開始前に受理した設定だけに、適用または破棄まで有効な予約を発行します。</summary>
    /// <returns>録画していない状態で発行した予約。開始中・録画中・保存処理中や保存失敗時は <see langword="null"/>。</returns>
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

        /// <inheritdoc/>
        public bool CanApply { get { lock (owner.gate) return !released && owner.phase == Phase.Off; } }

        /// <inheritdoc/>
        public void RecordApplicationResult(bool completed)
        {
            lock (owner.gate) owner.settingsNeedRecovery = !completed;
        }

        /// <summary>設定変更の予約を解放します。二度目以降は件数を変更しません。</summary>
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
