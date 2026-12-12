using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace EasyGet.Services.Agent;

/// <summary>One invocation, one request, one reply. Engine diagnostics never become protocol output.</summary>
public static class AgentHost
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public delegate Task<IUnattendedSession> OpenSession(
        Func<string, bool> allowCredentials, CancellationToken token);

    public static async Task<int> RunAsync(string[] args, TextReader input, Stream output,
        OpenSession openSession, CancellationToken cancellationToken = default)
    {
        AgentResponse result;
        try
        {
            if (args is not ([] or ["--agent"]))
                throw new JsonException();
            using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            readTimeout.CancelAfter(TimeSpan.FromSeconds(30));
            var request = await ReadRequestAsync(input, readTimeout.Token);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(request.TimeoutSeconds));
            var session = await openSession(request.CanUseCredentials, timeout.Token);
            using var tools = new AgentTools(session, request);
            result = await tools.RunAsync(timeout.Token);
        }
        catch (JsonException)
        {
            result = AgentResponse.Failed(AgentError.Invalid);
        }
        catch (Exception ex)
        {
            result = AgentResponse.Failed(AgentError.From(ex));
        }
        await JsonSerializer.SerializeAsync(output, result, JsonOptions, cancellationToken);
        await output.FlushAsync(cancellationToken);
        return result.Ok ? 0 : result.Error?.Code == "invalid_request" ? 2 : 1;
    }

    internal static async Task<AgentRequest> ReadRequestAsync(TextReader reader, CancellationToken token)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), token)) > 0)
        {
            if (text.Length + read > 1_048_576)
                throw new JsonException();
            text.Append(buffer, 0, read);
        }
        var json = text.ToString();
        if (Encoding.UTF8.GetByteCount(json) > 1_048_576)
            throw new JsonException();
        var request = JsonSerializer.Deserialize<AgentRequest>(json, JsonOptions);
        if (request is null || !request.IsValid())
            throw new JsonException();
        return request;
    }
}
