using System.Threading.Channels;
using DataSynx.Protocol.Agent.V1;
using Grpc.Core;

namespace DataSynx.Desktop.Tests;

/// <summary>
/// Serves an <see cref="AgentService.AgentServiceBase"/> to a real <see cref="AgentService.AgentServiceClient"/> in
/// process: the app's code runs unchanged, its calls reach the fake through the generated stubs, and errors arrive as
/// <see cref="RpcException"/> as they would over the socket.
/// </summary>
public sealed class InProcessInvoker : CallInvoker
{
    private readonly Dictionary<string, Delegate> _handlers = [];

    public InProcessInvoker(AgentService.AgentServiceBase service) => AgentService.BindService(new Binder(_handlers), service);

    private Delegate Handler(IMethod method) => _handlers.TryGetValue(method.FullName, out var h) ? h : throw new RpcException(new Status(StatusCode.Unimplemented, method.FullName));

    public override TResponse BlockingUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
        AsyncUnaryCall(method, host, options, request).ResponseAsync.GetAwaiter().GetResult();

    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
    {
        var handler = (UnaryServerMethod<TRequest, TResponse>)Handler(method);
        var context = new FakeContext(method.FullName, options.CancellationToken);
        var response = Run(() => handler(Copy(request), context));
        return new AsyncUnaryCall<TResponse>(response, Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => [], () => { });
    }

    public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
    {
        var handler = (ServerStreamingServerMethod<TRequest, TResponse>)Handler(method);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(options.CancellationToken);
        var context = new FakeContext(method.FullName, cts.Token);
        var channel = Channel.CreateUnbounded<TResponse>();
        var writer = new Writer<TResponse>(channel.Writer);
        _ = Task.Run(async () =>
        {
            try
            {
                await handler(Copy(request), writer, context);
                channel.Writer.TryComplete();
            }
            catch (OperationCanceledException)
            {
                channel.Writer.TryComplete(new RpcException(new Status(StatusCode.Cancelled, "cancelled")));
            }
            catch (Exception e)
            {
                channel.Writer.TryComplete(e is RpcException ? e : new RpcException(new Status(StatusCode.Unknown, e.Message)));
            }
        });
        return new AsyncServerStreamingCall<TResponse>(new Reader<TResponse>(channel.Reader, cts.Token), Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => [], cts.Cancel);
    }

    public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options) =>
        throw new NotSupportedException();

    public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options) =>
        throw new NotSupportedException();

    /// <summary>Like the wire: the server gets its own copy of the request.</summary>
    private static T Copy<T>(T message) => message is Google.Protobuf.IDeepCloneable<T> c ? c.Clone() : message;

    private static async Task<T> Run<T>(Func<Task<T>> call)
    {
        await Task.Yield(); // never complete synchronously, like a real call
        try
        {
            return await call();
        }
        catch (RpcException)
        {
            throw;
        }
        catch (Exception e)
        {
            throw new RpcException(new Status(StatusCode.Unknown, e.Message));
        }
    }

    private sealed class Binder(Dictionary<string, Delegate> handlers) : ServiceBinderBase
    {
        public override void AddMethod<TRequest, TResponse>(Method<TRequest, TResponse> method, UnaryServerMethod<TRequest, TResponse>? handler) => handlers[method.FullName] = handler!;

        public override void AddMethod<TRequest, TResponse>(Method<TRequest, TResponse> method, ServerStreamingServerMethod<TRequest, TResponse>? handler) => handlers[method.FullName] = handler!;
    }

    private sealed class Writer<T>(ChannelWriter<T> writer) : IServerStreamWriter<T>
    {
        public WriteOptions? WriteOptions { get; set; }

        public Task WriteAsync(T message) => writer.WriteAsync(message).AsTask();
    }

    private sealed class Reader<T>(ChannelReader<T> reader, CancellationToken cancellation) : IAsyncStreamReader<T>
    {
        public T Current { get; private set; } = default!;

        public async Task<bool> MoveNext(CancellationToken cancellationToken)
        {
            using var both = CancellationTokenSource.CreateLinkedTokenSource(cancellation, cancellationToken);
            try
            {
                if (!await reader.WaitToReadAsync(both.Token))
                {
                    return false;
                }
            }
            catch (OperationCanceledException)
            {
                throw new RpcException(new Status(StatusCode.Cancelled, "Call canceled by the client."));
            }

            Current = await reader.ReadAsync(both.Token);
            return true;
        }
    }

    private sealed class FakeContext(string method, CancellationToken cancellation) : ServerCallContext
    {
        protected override string MethodCore => method;
        protected override string HostCore => "localhost";
        protected override string PeerCore => "unix:test";
        protected override DateTime DeadlineCore => DateTime.MaxValue;
        protected override Metadata RequestHeadersCore => [];
        protected override CancellationToken CancellationTokenCore => cancellation;
        protected override Metadata ResponseTrailersCore => [];
        protected override Status StatusCore { get; set; }
        protected override WriteOptions? WriteOptionsCore { get; set; }
        protected override AuthContext AuthContextCore => new(null, []);
        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) => throw new NotSupportedException();
        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
    }
}
