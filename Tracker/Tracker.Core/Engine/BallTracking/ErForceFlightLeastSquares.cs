namespace Tracker.Core.Balls;

/// <summary>飛行再構成に用いる単精度の最小二乗解と分解診断値。</summary>
/// <param name="Values">元の列順に復元した解。</param>
/// <param name="Rank">相対許容で判定する階数。</param>
/// <param name="SolvePivots">実際の上三角解法に使うピボット数。</param>
/// <param name="Permutation">分解後の列に対応する元の列番号。</param>
internal readonly record struct FlightLeastSquaresSolution(float[] Values, int Rank, int SolvePivots, int[] Permutation);

/// <summary>小さい密行列を列ピボット付き直交変換で解く。階数と解の打切り条件は区別する。</summary>
internal static class ErForceFlightLeastSquares
{
    private const float UnitRoundoff = 1.1920928955078125e-7f;

    /// <summary>観測方程式を直交変換し、選択した有効列の係数を求める。</summary>
    /// <param name="design">観測行列（観測数×未知数）。</param>
    /// <param name="target">各観測の右辺。</param>
    /// <returns>解と単精度分解の診断値。</returns>
    internal static FlightLeastSquaresSolution Solve(float[,] design, float[] target)
    {
        var rows = design.GetLength(0);
        var columns = design.GetLength(1);
        var diagonal = Math.Min(rows, columns);
        var matrix = (float[,])design.Clone();
        var rhs = (float[])target.Clone();
        var order = Enumerable.Range(0, columns).ToArray();
        var norms = order.Select(column => Norm(matrix, column, 0)).ToArray();
        var initialNorm = norms.Max() * UnitRoundoff;
        var solveCutoff = initialNorm * initialNorm / rows;
        var direct = (float[])norms.Clone();
        var solveCount = diagonal;
        var maxPivot = 0f;
        for (var k = 0; k < diagonal; k++)
        {
            var selected = k;
            for (var j = k + 1; j < columns; j++)
                if (norms[j] > norms[selected]) selected = j;
            if (solveCount == diagonal && norms[selected] * norms[selected] < solveCutoff * (rows - k))
                solveCount = k;
            if (selected != k)
            {
                (order[k], order[selected]) = (order[selected], order[k]);
                (norms[k], norms[selected]) = (norms[selected], norms[k]);
                (direct[k], direct[selected]) = (direct[selected], direct[k]);
                for (var i = 0; i < rows; i++)
                    (matrix[i, k], matrix[i, selected]) = (matrix[i, selected], matrix[i, k]);
            }

            var head = matrix[k, k];
            var tail = SquaredNorm(matrix, k, k + 1);
            var beta = head;
            if (tail > 1.17549435e-38f)
            {
                beta = MathF.CopySign(MathF.Sqrt(head * head + tail), head >= 0 ? -1 : 1);
                var scale = head - beta;
                var tau = (beta - head) / beta;
                for (var i = k + 1; i < rows; i++) matrix[i, k] /= scale;
                for (var j = k + 1; j < columns; j++)
                {
                    double inner = 0;
                    for (var i = k + 1; i < rows; i++) inner += matrix[i, k] * matrix[i, j];
                    var factor = (matrix[k, j] + (float)inner) * tau;
                    matrix[k, j] -= factor;
                    for (var i = k + 1; i < rows; i++) matrix[i, j] -= matrix[i, k] * factor;
                }
                if (k < solveCount)
                {
                    double inner = 0;
                    for (var i = k + 1; i < rows; i++) inner += matrix[i, k] * rhs[i];
                    var factor = (rhs[k] + (float)inner) * tau;
                    rhs[k] -= factor;
                    for (var i = k + 1; i < rows; i++) rhs[i] -= matrix[i, k] * factor;
                }
            }
            matrix[k, k] = beta;
            maxPivot = MathF.Max(maxPivot, MathF.Abs(beta));
            for (var j = k + 1; j < columns; j++)
            {
                if (norms[j] == 0) continue;
                var ratio = MathF.Abs(matrix[k, j]) / norms[j];
                var fraction = MathF.Max(0, (1 - ratio) * (1 + ratio));
                var reliability = norms[j] / direct[j];
                if (fraction * reliability * reliability <= MathF.Sqrt(UnitRoundoff))
                    norms[j] = direct[j] = Norm(matrix, j, k + 1);
                else
                    norms[j] *= MathF.Sqrt(fraction);
            }
        }

        var rank = Enumerable.Range(0, solveCount).Count(k => MathF.Abs(matrix[k, k]) > maxPivot * (UnitRoundoff * diagonal));
        var values = new float[columns];
        for (var k = solveCount - 1; k >= 0; k--)
        {
            values[order[k]] = rhs[k] / matrix[k, k];
            for (var i = 0; i < k; i++) rhs[i] -= matrix[i, k] * values[order[k]];
        }
        return new(values, rank, solveCount, order);
    }

    /// <summary>指定列の残りの二乗和を求める。</summary>
    private static float SquaredNorm(float[,] matrix, int column, int start)
    {
        double value = 0;
        for (var i = start; i < matrix.GetLength(0); i++) value += matrix[i, column] * matrix[i, column];
        return (float)value;
    }

    /// <summary>指定列の残りのユークリッド長を求める。</summary>
    private static float Norm(float[,] matrix, int column, int start) => MathF.Sqrt(SquaredNorm(matrix, column, start));
}
