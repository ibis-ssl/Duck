using System.Text;
using Celly;
using Celly.Ast;
using Celly.Checking;
using Celly.Common;
using Celly.Stdlib;
using Celly.Types;
using Celly.Values;
using YamlDotNet.RepresentationModel;

namespace Configuration.Composition;

/// <summary>合成一回分の条件予算を共有し、宣言済み引数だけを参照する CEL を検査・評価します。</summary>
internal sealed class IncludeConditions(int budget, CancellationToken token)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly FunctionRegistry Functions = StandardFunctions.CreateRegistry();

    private int _conditionCount;
    private static readonly CelProgram And = Logical("_left && _right");
    private static readonly CelProgram Or = Logical("_left || _right");

    /// <summary>通常の式エラーの扱いも CEL に合わせるため、真偽演算だけを固定の式として準備します。</summary>
    private static CelProgram Logical(string operation)
    {
        var env = CelEnv.Create(new CelEnvSettings
        {
            DisableMacros = true,
            Declarations = [new VariableDecl("_left", CelType.Bool), new VariableDecl("_right", CelType.Bool)]
        });
        return env.Program(env.Parse(operation).Ast!);
    }

    /// <summary>子のパス解決前に条件を判定します。診断には式の位置だけを渡します。</summary>
    internal bool Evaluate(YamlScalarNode node, IReadOnlyDictionary<string, ScalarValue> values)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var expression = node.Value ?? "";
            if (++_conditionCount > 256 || expression.Length > 4096 || Utf8.GetByteCount(expression) > 4096 || values.Count > 256)
                throw new CompositionFailure(CompositionErrorCode.ConditionLimitExceeded, node);

            var declarations = new List<VariableDecl>();
            foreach (var (name, argument) in values)
            {
                token.ThrowIfCancellationRequested();
                if (name.Length > 256 || Utf8.GetByteCount(name) > 256)
                    throw new CompositionFailure(CompositionErrorCode.ConditionLimitExceeded, node);
                declarations.Add(new VariableDecl(name, argument.Kind switch
                {
                    ScalarValueKind.Integer => CelType.Int,
                    ScalarValueKind.Double => CelType.Double,
                    ScalarValueKind.Boolean => CelType.Bool,
                    _ => CelType.String
                }));
            }
            var env = CelEnv.Create(new CelEnvSettings
            {
                DisableMacros = true, EnableOptionalSyntax = false, Declarations = declarations
            });
            token.ThrowIfCancellationRequested();
            var ast = env.Parse(expression).Ast ?? throw new CompositionFailure(CompositionErrorCode.InvalidCondition, node);
            int count = 0;
            Inspect(ast.Expr, values, node, 1, ref count);
            var check = env.Check(ast);
            if (check.HasErrors || check.TypeOf(ast.Expr) != CelType.Bool)
                throw new CompositionFailure(CompositionErrorCode.InvalidCondition, node);
            token.ThrowIfCancellationRequested();
            CheckTypes(ast.Expr, check, node);
            var result = Visit(ast.Expr, values, node);
            token.ThrowIfCancellationRequested();
            return result is BoolValue b ? b.Value : throw new CompositionFailure(CompositionErrorCode.InvalidCondition, node);
        }
        catch (Exception error) when (error is not (OperationCanceledException or CompositionFailure or OutOfMemoryException))
        {
            // 依存の例外には入力由来の名前や文字列が含まれ得るため転送しない。
            throw new CompositionFailure(CompositionErrorCode.InvalidCondition, node);
        }
    }

    /// <summary>短絡する枝を含む構文木全体を先に検査し、解析と実行に必要な量を予約します。</summary>
    private void Inspect(Expr expr, IReadOnlyDictionary<string, ScalarValue> values, YamlScalarNode node, int depth, ref int count)
    {
        token.ThrowIfCancellationRequested();
        if (++count > 64 || depth > 16 || --budget < 0)
            throw new CompositionFailure(CompositionErrorCode.ConditionLimitExceeded, node);
        switch (expr)
        {
            case IdentExpr id when values.TryGetValue(id.Name, out var value):
                if (value.String is { } text) ChargeString(text, node);
                break;
            case ConstExpr { Value.Kind: ConstantKind.String } c:
                ChargeString(c.Value.StringValue, node);
                break;
            case ConstExpr { Value.Kind: ConstantKind.Bool or ConstantKind.Int }:
            case ConstExpr { Value.Kind: ConstantKind.Double } real when double.IsFinite(real.Value.DoubleValue):
                break;
            case CallExpr { Target: null } call when Allowed(call):
                foreach (var child in call.Args) Inspect(child, values, node, depth + 1, ref count);
                break;
            default:
                throw new CompositionFailure(CompositionErrorCode.UnsupportedCondition, node);
        }
    }

    /// <summary>文字列を比較する各箇所で UTF-8 バイト数を加算します。</summary>
    private void ChargeString(string text, YamlScalarNode node)
    {
        if (text.Length > 256) throw new CompositionFailure(CompositionErrorCode.ConditionLimitExceeded, node);
        int length = Utf8.GetByteCount(text);
        if (length > 256 || (budget -= length) < 0)
            throw new CompositionFailure(CompositionErrorCode.ConditionLimitExceeded, node);
    }

    /// <summary>標準のスカラー演算に限定し、任意関数やレシーバーへの呼び出しを拒みます。</summary>
    private static bool Allowed(CallExpr call) => call.Function switch
    {
        Operators.LogicalNot or Operators.Negate => call.Args.Count == 1,
        Operators.LogicalAnd or Operators.LogicalOr or Operators.Equals or Operators.NotEquals
            or Operators.Less or Operators.LessEquals or Operators.Greater or Operators.GreaterEquals
            or Operators.Add or Operators.Subtract or Operators.Multiply or Operators.Divide or Operators.Modulo => call.Args.Count == 2,
        _ => false
    };

    /// <summary>異種比較と文字列連結を拒み、算術は同型の数値に限ります。</summary>
    private static void CheckTypes(Expr expr, CheckResult check, YamlScalarNode node)
    {
        if (expr is not CallExpr call) return;
        if ((call.Args.Count == 2 && check.TypeOf(call.Args[0]) != check.TypeOf(call.Args[1])) ||
            (call.Function == Operators.Add && check.TypeOf(expr) == CelType.String))
            throw new CompositionFailure(CompositionErrorCode.InvalidCondition, node);
        foreach (var arg in call.Args) CheckTypes(arg, check, node);
    }

    /// <summary>各節点の直前で中止を検査します。取消と予算超過は CEL の真偽演算が吸収できない例外です。</summary>
    private CelValue Visit(Expr expr, IReadOnlyDictionary<string, ScalarValue> values, YamlScalarNode node)
    {
        token.ThrowIfCancellationRequested();
        if (expr is IdentExpr id)
        {
            var v = values[id.Name];
            return v.Kind switch
            {
                ScalarValueKind.Boolean => BoolValue.Of(v.Boolean),
                ScalarValueKind.Integer => IntValue.Of(v.Integer),
                ScalarValueKind.Double => DoubleValue.Of(v.Double),
                _ => StringValue.Of(v.String!)
            };
        }
        if (expr is ConstExpr c)
            return c.Value.Kind switch
            {
                ConstantKind.Bool => BoolValue.Of(c.Value.BoolValue),
                ConstantKind.Int => IntValue.Of(c.Value.IntValue),
                ConstantKind.Double => DoubleValue.Of(c.Value.DoubleValue),
                _ => StringValue.Of(c.Value.StringValue)
            };
        var call = (CallExpr)expr;
        var left = Visit(call.Args[0], values, node);
        if (call.Function is Operators.LogicalAnd or Operators.LogicalOr)
        {
            // 判定済みの左辺だけで決まらない場合、通常の式エラーを含めて CEL に渡す。
            bool decisive = call.Function == Operators.LogicalOr;
            if (left is BoolValue first && first.Value == decisive) return first;
            var right = Visit(call.Args[1], values, node);
            token.ThrowIfCancellationRequested();
            return (decisive ? Or : And).Eval(new Dictionary<string, object?> { ["_left"] = left, ["_right"] = right });
        }
        CelValue[] args = call.Args.Count == 1 ? [left] : [left, Visit(call.Args[1], values, node)];
        token.ThrowIfCancellationRequested();
        var result = args.FirstOrDefault(a => a is ErrorValue) ?? Functions.Find(call.Function)!(args);
        if (result is DoubleValue number && !double.IsFinite(number.Value))
            throw new CompositionFailure(CompositionErrorCode.InvalidCondition, node);
        return result;
    }
}
