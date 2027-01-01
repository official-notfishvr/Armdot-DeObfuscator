using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Fishy.Infrastructure.Implementation;

internal sealed partial class ControlFlowGraph
{
    private readonly IReadOnlyDictionary<Instruction, int> _instructionIndexes;
    private readonly IReadOnlyDictionary<Instruction, ControlFlowBlock> _instructionBlocks;

    private ControlFlowGraph(IReadOnlyList<ControlFlowBlock> blocks, IReadOnlyList<ControlFlowEdge> backEdges, IReadOnlyDictionary<Instruction, int> instructionIndexes, IReadOnlyDictionary<Instruction, ControlFlowBlock> instructionBlocks)
    {
        Blocks = blocks;
        BackEdges = backEdges;
        _instructionIndexes = instructionIndexes;
        _instructionBlocks = instructionBlocks;
    }

    public IReadOnlyList<ControlFlowBlock> Blocks { get; }

    public ControlFlowBlock Entry => Blocks[0];

    public IReadOnlyList<ControlFlowEdge> BackEdges { get; }
    public int InstructionCount => _instructionIndexes.Count;

    public int BlockCount => Blocks.Count;

    public IEnumerable<ControlFlowBlock> ReachableBlocks => GetReachableBlocks();

    public bool TryGetInstructionIndex(Instruction instruction, out int index) => _instructionIndexes.TryGetValue(instruction, out index);

    public bool TryGetBlock(Instruction instruction, out ControlFlowBlock block) => _instructionBlocks.TryGetValue(instruction, out block!);

    public bool TryGetBlockAtInstructionIndex(int instructionIndex, out ControlFlowBlock block)
    {
        var low = 0;
        var high = Blocks.Count - 1;
        while (low <= high)
        {
            var middle = low + ((high - low) / 2);
            var candidate = Blocks[middle];
            if (instructionIndex < candidate.Start)
                high = middle - 1;
            else if (instructionIndex >= candidate.End)
                low = middle + 1;
            else
            {
                block = candidate;
                return true;
            }
        }
        block = null!;
        return false;
    }

    public IReadOnlyList<ControlFlowBlock> GetReachableBlocks(ControlFlowBlock? start = null)
    {
        var first = start ?? Entry;
        if (!Blocks.Contains(first))
            throw new ArgumentException("Start block does not belong to this graph.", nameof(start));

        var visited = new HashSet<ControlFlowBlock> { first };
        var pending = new Queue<ControlFlowBlock>();
        var result = new List<ControlFlowBlock>();
        pending.Enqueue(first);
        while (pending.Count > 0)
        {
            var block = pending.Dequeue();
            result.Add(block);
            foreach (var edge in block.OutgoingEdges)
                if (visited.Add(edge.Target))
                    pending.Enqueue(edge.Target);
        }
        return result;
    }

    public ControlFlowBlock GetBlock(Instruction instruction) => _instructionBlocks.TryGetValue(instruction, out var block) ? block : throw new ArgumentException("Instruction does not belong to this graph's method body.", nameof(instruction));
}
