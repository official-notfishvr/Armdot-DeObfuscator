using System.Collections.Generic;

namespace Fishy.Infrastructure.Implementation;

internal sealed record ControlFlowGraphOptions(int TargetBlockInstructionCount = 0, bool AllowUnreachableBlocks = false, bool RequireEmptyStackAtBlockBoundaries = true);

internal enum ControlFlowEdgeKind
{
    Branch,
    TakenBranch,
    Fallthrough,
    SwitchCase,
    SwitchDefault,
}

internal sealed class ControlFlowEdge(ControlFlowBlock source, ControlFlowBlock target, ControlFlowEdgeKind kind, int? switchCaseIndex = null)
{
    public ControlFlowBlock Source { get; } = source;
    public ControlFlowBlock Target { get; } = target;
    public ControlFlowEdgeKind Kind { get; } = kind;
    public int? SwitchCaseIndex { get; } = switchCaseIndex;
}

internal sealed class ControlFlowBlock(int index, int start, int end)
{
    public int Index { get; } = index;
    public int Start { get; } = start;
    public int End { get; } = end;
    public IReadOnlyList<ControlFlowEdge> OutgoingEdges { get; private set; } = [];
    public IReadOnlyList<ControlFlowEdge> IncomingEdges { get; private set; } = [];
    public IReadOnlySet<ControlFlowBlock> Dominators { get; private set; } = new HashSet<ControlFlowBlock>();
    public ControlFlowBlock? ImmediateDominator { get; internal set; }
    public int EntryStackDepth { get; internal set; }
    public int ExitStackDepth { get; internal set; }
    public int LoopDepth { get; internal set; }
    public bool IsLoopHeader { get; internal set; }

    internal void SetOutgoingEdges(IReadOnlyList<ControlFlowEdge> outgoing) => OutgoingEdges = outgoing;

    internal void SetIncomingEdges(IReadOnlyList<ControlFlowEdge> incoming) => IncomingEdges = incoming;

    internal void SetDominators(IEnumerable<ControlFlowBlock> dominators) => Dominators = dominators.ToHashSet();
}
