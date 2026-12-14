namespace Tracker.Core.Robots;

internal readonly record struct RobotSample(long SourceNs, int Camera, Kinematics Value);

internal readonly record struct Correction(RobotSample Observation, Kinematics Prior, Kinematics Posterior);

internal readonly record struct FilterTrace(
    int Filter, int Primary, bool Switched, double Variance, ProcessNoise Noise, Correction Update);

// 比較する境界はすべて SSL フィールド座標、mm・rad・秒。時刻だけは ns の整数。
// 位置と速度の相関を持つ状態は比較器専用で、製品の状態から作り上げない。
internal readonly record struct CandidateView(
    int Filter, int Primary, long LastPrimaryNs, bool HasFuture, Kinematics Anchor);

internal readonly record struct ObservationInput(
    RobotSample? Incoming, long PreviousCameraNs, int NextFilter, bool ProductStarted,
    CandidateView[]? Candidates, IReadOnlyList<RobotSample> Product);

internal readonly record struct Assignment(int Filter, int? Parent, bool Create, int? DispatchCamera, RobotSample Sample);

internal readonly record struct PredictionInput(
    int Filter, int Primary, long PreviousNs, bool Switched, MotionEstimate Previous, RobotSample Sample);

internal readonly record struct Prediction(
    int Filter, int Primary, long PreviousNs, bool Switched, RobotSample Sample,
    Kinematics Previous, MotionEstimate Prior, Kinematics Measurement, ProcessNoise Noise);

internal readonly record struct Corrected(
    int Filter, int Primary, long UpdatedNs, MotionEstimate Estimate, double Variance, double AngleVariance);

internal readonly record struct OutputInput(long QueryNs, Corrected? Track, IReadOnlyList<RobotSample> Published);

// 内部状態を渡すブロックは型で接続する。入力は値で与え、ログ再生にも前回の呼び出しを要求しない。
internal interface IRobotBlock<in TInput, out TOutput>
{
    TOutput Run(TInput input);
}

internal interface IRobotBlockTrace
{
    void Write<TInput, TResult>(string block, TInput input, TResult result);
}

internal interface IRobotObservationBlock : IRobotBlock<ObservationInput, Assignment[]>
{
    bool UsesCandidates { get; }
}
