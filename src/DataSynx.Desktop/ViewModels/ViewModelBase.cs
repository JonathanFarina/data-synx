using CommunityToolkit.Mvvm.ComponentModel;
using Grpc.Core;

namespace DataSynx.Desktop.ViewModels;

/// <summary>What every screen has: a busy flag while a call to the agent runs, and the last error in words.</summary>
public abstract partial class ViewModelBase : ObservableObject
{
    /// <summary>A call to the agent is running.</summary>
    [ObservableProperty]
    public partial bool Busy { get; set; }

    /// <summary>What went wrong last, for the user; empty if nothing.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string Error { get; set; } = string.Empty;

    /// <summary>Whether there's an error to show.</summary>
    public bool HasError => Error.Length > 0;

    /// <summary>Runs a call to the agent: busy meanwhile, and its failure shown as <see cref="Error"/>.</summary>
    /// <returns>Whether it succeeded.</returns>
    protected async Task<bool> RunAsync(Func<Task> call)
    {
        ArgumentNullException.ThrowIfNull(call);
        Busy = true;
        Error = string.Empty;
        try
        {
            await call().ConfigureAwait(true);
            return true;
        }
        catch (RpcException e)
        {
            Error = Describe(e);
            return false;
        }
        finally
        {
            Busy = false;
        }
    }

    /// <summary>An agent error in words.</summary>
    public static string Describe(RpcException e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return e.StatusCode switch
        {
            StatusCode.Unavailable => "DataSynx's background service isn't answering. It may be starting; try again in a moment.",
            StatusCode.Unauthenticated when e.Status.Detail.Length == 0 => "That didn't work. Check what you typed and try again.",
            _ when e.Status.Detail.Length > 0 => e.Status.Detail,
            _ => "Something went wrong. Try again.",
        };
    }
}
