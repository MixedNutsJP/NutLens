using System;
using System.Threading;
using System.Threading.Tasks;
using NutLens.Core.Analysis;
using NutLens.Core.Settings;

namespace NutLens.Analysis;

/// <summary>
/// <see cref="ClaudeInvocation.Provider"/> に応じて Claude Code と Antigravity CLI へ振り分ける（ADR-0043 決定 4）。
/// </summary>
public sealed class RoutingAnalysisEngine : IAnalysisEngine
{
    private readonly IAnalysisEngine claude;
    private readonly IAnalysisEngine antigravity;

    public RoutingAnalysisEngine(IAnalysisEngine claude, IAnalysisEngine antigravity)
    {
        ArgumentNullException.ThrowIfNull(claude);
        ArgumentNullException.ThrowIfNull(antigravity);

        this.claude = claude;
        this.antigravity = antigravity;
    }

    public Task<ClaudeRunOutput> RunAsync(
        ClaudeInvocation invocation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);

        IAnalysisEngine target = invocation.Provider == AnalysisProvider.Antigravity
            ? this.antigravity
            : this.claude;

        return target.RunAsync(invocation, cancellationToken);
    }
}
