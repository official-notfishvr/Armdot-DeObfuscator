using dnlib.DotNet;

namespace Fishy.Processing.Api;

public sealed class ProcessingContext(ModuleDef module, string inputPath, string outputPath, Action<string>? progress = null)
{
    public ModuleDef Module { get; } = module;
    public string InputPath { get; } = inputPath;
    public string OutputPath { get; } = outputPath;
    public Action<string>? Progress { get; } = progress;
    public IList<ITransform> Stages { get; } = new List<ITransform>();
    public int ChangedItems { get; set; }

    public void ReportMethodProgress(string stageName, int processed, int total, string currentItem = "")
    {
        if (processed <= 0)
            return;

        if (processed % 100 == 0 || processed == total)
            Progress?.Invoke($"{stageName}: processed {processed}/{total} methods{(string.IsNullOrEmpty(currentItem) ? string.Empty : $" ({currentItem})")}");
    }
}
