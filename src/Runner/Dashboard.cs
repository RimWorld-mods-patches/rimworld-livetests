using System.Net;
using System.Reflection;
using System.Text;

namespace LiveTests.Runner;

/// <summary>
/// Serves a live page of the run on this machine only: the page at /, and the run's state at /api/status, which the page
/// polls. It stops with the runner; the page then keeps the last state it got.
/// </summary>
internal sealed class Dashboard : IAsyncDisposable
{
    private static readonly Lazy<byte[]> Page = new(() =>
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("dashboard.html")!;
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    });

    private readonly HttpListener listener;
    private readonly RunStatus status;
    private readonly string host;
    private readonly Task loop;
    private long lastPollTicks;
    private volatile bool servedResult;

    public string Url { get; }

    private Dashboard(HttpListener listener, RunStatus status, string host, string url)
    {
        this.listener = listener;
        this.status = status;
        this.host = host;
        Url = url;
        loop = Task.Run(LoopAsync);
    }

    public static Dashboard Start(int port, RunStatus status)
    {
        // Loopback only. Windows' HTTP service lets a user without administrator rights take localhost only; .NET's own
        // listener elsewhere binds localhost to ::1 alone, which a client that resolves localhost to 127.0.0.1 misses.
        var host = OperatingSystem.IsWindows() ? "localhost" : "127.0.0.1";
        var url = $"http://{host}:{port}/";
        var listener = new HttpListener();
        listener.Prefixes.Add(url);
        try
        {
            listener.Start();
        }
        catch (HttpListenerException e)
        {
            listener.Close();
            throw new SetupException($"Could not serve the dashboard on port {port}: {e.Message}. Choose another --port.");
        }
        return new Dashboard(listener, status, host, url);
    }

    private async Task LoopAsync()
    {
        while (listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }
            _ = Task.Run(() => Handle(context));
        }
    }

    private void Handle(HttpListenerContext context)
    {
        var request = context.Request;
        var response = context.Response;
        try
        {
            // A site that points a name of its own at 127.0.0.1 sends that name: only the name served here is answered.
            if (request.Url?.Host != host)
                Send(response, request, 403, "text/plain; charset=utf-8", "Forbidden"u8.ToArray());
            else if (request.HttpMethod is not ("GET" or "HEAD"))
                Send(response, request, 405, "text/plain; charset=utf-8", "Method not allowed"u8.ToArray());
            else if (request.Url.AbsolutePath == "/")
                Send(response, request, 200, "text/html; charset=utf-8", Page.Value);
            else if (request.Url.AbsolutePath == "/api/status")
            {
                var snapshot = status.Snapshot(long.TryParse(request.QueryString["after"], out var after) ? after : 0);
                Interlocked.Exchange(ref lastPollTicks, DateTime.UtcNow.Ticks);
                Send(response, request, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(snapshot.ToJsonString()));
                if ((bool)snapshot["done"]!) servedResult = true;
            }
            else
                Send(response, request, 404, "text/plain; charset=utf-8", "Not found"u8.ToArray());
        }
        catch (Exception e) when (e is HttpListenerException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The page went away mid-response.
        }
        finally
        {
            try
            {
                response.Close();
            }
            catch (Exception e) when (e is HttpListenerException or IOException or ObjectDisposedException or InvalidOperationException)
            {
            }
        }
    }

    private static void Send(HttpListenerResponse response, HttpListenerRequest request, int code, string type, byte[] body)
    {
        response.StatusCode = code;
        response.ContentType = type;
        response.Headers["Cache-Control"] = "no-store";
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.ContentLength64 = body.Length;
        if (request.HttpMethod != "HEAD") response.OutputStream.Write(body);
    }

    /// <summary>Lets a page that is watching the run fetch its result, for up to 3 seconds, then stops serving.</summary>
    public async ValueTask DisposeAsync()
    {
        var watched = DateTime.UtcNow - new DateTime(Interlocked.Read(ref lastPollTicks), DateTimeKind.Utc) < TimeSpan.FromSeconds(5);
        var until = DateTime.UtcNow.AddSeconds(3);
        while (watched && !servedResult && DateTime.UtcNow < until) await Task.Delay(100);
        listener.Stop();
        listener.Close();
        await loop;
    }
}
