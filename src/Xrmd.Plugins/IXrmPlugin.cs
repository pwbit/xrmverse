namespace Xrmd.Plugins;

/// <summary>
/// An in-process xrmverse plug-in. The server creates a new instance for every execution, with the type's public parameterless
/// constructor, and calls <see cref="ExecuteAsync"/> once; settings come from <see cref="PluginContext.Configuration"/> and
/// <see cref="PluginContext.SecureConfiguration"/>.
/// </summary>
public interface IXrmPlugin
{
    /// <summary>Runs the plug-in for one step of one operation.</summary>
    /// <param name="context">The operation being run: its message, its records and parameters, and the services of the step.</param>
    /// <param name="cancellationToken">Cancelled when the request is cancelled or the step's time limit is reached.</param>
    /// <returns>A task that completes when the plug-in is done; a fault fails the step.</returns>
    Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken);
}
