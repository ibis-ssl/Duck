namespace Tracker.Core.Robots;

/// <summary>観測時刻と候補の近さから機体の関連付けを決める。</summary>
internal sealed class ErForceObservation : IRobotObservationBlock
{
    /// <summary>カメラごとの候補の引継ぎと失効が必要かどうかを返す。</summary>
    public bool UsesCandidates => true;

    /// <summary>更新する候補と引継ぎ元を、カメラごとの撮影時刻と距離から決める。</summary>
    public Assignment[] Run(ObservationInput input) => Run(input, false);

    /// <summary>同じ受理パケット内の同ID検出だけ、等しい撮影時刻の関連付けを許す。</summary>
    internal Assignment[] Run(ObservationInput input, bool samePacketRepeat)
    {
        if (input.Candidates is null)
        {
            throw new InvalidDataException("製品の採用列だけから ER の候補履歴は復元できません。全 ER 構成で記録してください。");
        }

        if (input.Incoming is not { } incoming || incoming.SourceNs < input.PreviousCameraNs ||
            !samePacketRepeat && incoming.SourceNs == input.PreviousCameraNs)
        {
            return [];
        }

        var selected = new Dictionary<int, int>();
        int? nearest = null;
        var minimum = 0.5f;
        foreach (var candidate in input.Candidates)
        {
            if (incoming.Camera != candidate.Primary
                && incoming.SourceNs - candidate.LastPrimaryNs > 42_000_000)
            {
                continue;
            }

            var distance = DistanceMetres(incoming.Value, candidate.Anchor);
            if (distance > 0.5f)
            {
                continue;
            }

            if (distance < minimum)
            {
                nearest = candidate.Filter;
                minimum = distance;
            }

            // 本家の同一 ID の競合時の挙動。0 番は先頭、それ以外は末尾の適格候補を採る。
            if (candidate.Primary != 0 || !selected.ContainsKey(candidate.Primary))
            {
                selected[candidate.Primary] = candidate.Filter;
            }
        }

        var updates = new SortedDictionary<int, Assignment>();
        // 500 mm ちょうどはカメラ別の候補には残るが、全体の引継ぎ先にはならない。
        if (nearest is null || !selected.ContainsKey(incoming.Camera))
        {
            selected.Remove(incoming.Camera);
            updates[incoming.Camera] = new Assignment(input.NextFilter, nearest, true, incoming.Camera, incoming);
        }

        foreach (var (primary, filter) in selected)
        {
            updates[primary] = new Assignment(filter, null, false, primary, incoming);
        }

        return updates.Values.ToArray();
    }

    private static float DistanceMetres(Kinematics sample, Kinematics anchor)
    {
        // 距離境界はメートル系の単精度。mm 系の倍精度では 500 mm 付近の採否が変わる。
        var dx = (float)(sample.X / 1000) - (float)(anchor.X / 1000);
        var dy = (float)(sample.Y / 1000) - (float)(anchor.Y / 1000);
        return MathF.Sqrt(dx * dx + dy * dy);
    }
}
