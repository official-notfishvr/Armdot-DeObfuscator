namespace Fishy.Processing.Api;

public interface ITransform
{
    string Name { get; }
    int Apply(ProcessingContext context);
}

public interface IPostWriteTransform : ITransform
{
    void AfterWrite(ProcessingContext context);
}
