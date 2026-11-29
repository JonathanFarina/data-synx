using System.Text;

namespace DataSynx.Secrets;

/// <summary>What the key-provider adapters share (F-2.10).</summary>
public static class KeyProviderSupport
{
    /// <summary>
    /// The associated data a KMS binds a data key to: the secret's purpose, under a label, so a wrapped key can't be
    /// opened for another purpose (the same binding the local keyring makes).
    /// </summary>
    public static byte[] Aad(string context) => [.. "dsx/server-kek/v1\0"u8, .. Encoding.UTF8.GetBytes(context ?? throw new ArgumentNullException(nameof(context)))];

    /// <summary>Data keys are always 256-bit.</summary>
    public const int DataKeyBytes = 32;

    /// <summary>Runs an initialisation once; callers after a failure try again.</summary>
    public sealed class Once(Func<CancellationToken, Task> init) : IDisposable
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private volatile bool _done;

        /// <summary>Whether it has run.</summary>
        public bool Done => _done;

        /// <inheritdoc />
        public void Dispose() => _gate.Dispose();

        /// <summary>Runs it unless it has already succeeded.</summary>
        public async ValueTask RunAsync(CancellationToken cancellationToken)
        {
            if (_done)
            {
                return;
            }

            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!_done)
                {
                    await init(cancellationToken).ConfigureAwait(false);
                    _done = true;
                }
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    /// <summary>The error for using an adapter before it has connected.</summary>
    public static InvalidOperationException NotInitialised(string provider) =>
        new($"The {provider} key provider hasn't connected yet (InitializeAsync runs at host start-up).");
}
