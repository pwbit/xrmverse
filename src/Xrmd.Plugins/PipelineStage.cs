namespace Xrmd.Plugins;

/// <summary>The stage of the pipeline a step runs on; the values are the stage numbers of a step registration.</summary>
public enum PipelineStage
{
    /// <summary>Before the operation, outside the database transaction when the operation starts one.</summary>
    PreValidation = 10,

    /// <summary>Before the operation, inside its transaction.</summary>
    PreOperation = 20,

    /// <summary>The operation itself: the main operation of a custom API.</summary>
    MainOperation = 30,

    /// <summary>After the operation, inside its transaction when synchronous, or later when asynchronous.</summary>
    PostOperation = 40,
}
