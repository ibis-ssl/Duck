namespace Tracker.DebugHost.Vision;

/// <summary>実行中の録画の開始・停止と、直近の保存エラーを管理します。</summary>
public sealed class VisionPacketCaptureRuntimeControl
{
    private readonly object gate = new();
    private readonly bool allowEnable;
    private bool enabled;
    private readonly Action<bool>? changeCapture;
    /// <summary>最後の保存失敗の理由。完成したファイルとしては扱いません。</summary>
    /// <value>最後に失敗した状態切替の理由。初期状態と、状態切替に成功した後は <see langword="null"/> です。</value>
    public string? LastError { get; private set; }

    /// <summary>
    /// capture の初期状態と実行中に有効化できるかを指定します。
    /// </summary>
    /// <param name="initialEnabled">起動時に記録を有効にする場合は <see langword="true"/>。</param>
    /// <param name="allowEnable">実行中の Capture On を許可する場合は <see langword="true"/>。</param>
    /// <param name="changeCapture">状態変更と同時に実行する保存処理です。</param>
    public VisionPacketCaptureRuntimeControl(bool initialEnabled, bool allowEnable = true, Action<bool>? changeCapture = null)
    {
        this.allowEnable = allowEnable;
        this.changeCapture = changeCapture;
        if (initialEnabled && allowEnable) SetEnabled(true);
    }

    /// <summary>実行中の Capture On を許可するかを取得します。</summary>
    public bool CanEnable => allowEnable;

    /// <summary>現在の capture 状態を取得します。</summary>
    public bool Enabled
    {
        get
        {
            lock (gate)
            {
                return enabled;
            }
        }
    }

    /// <summary>
    /// capture 状態を変更します。ReplayOnly では有効化要求を拒否します。
    /// </summary>
    /// <param name="value">有効化する場合は <see langword="true"/>。</param>
    /// <returns>要求を適用した場合は <see langword="true"/>。</returns>
    public bool SetEnabled(bool value)
    {
        lock (gate)
        {
            if (value && !allowEnable)
            {
                return false;
            }

            if (enabled == value) return true;
            try
            {
                LastError = null;
                changeCapture?.Invoke(value);
                enabled = value;
                return true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                enabled = false;
                LastError = ex.Message;
                return false;
            }
        }
    }
}
