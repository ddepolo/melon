using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Melon.Sync;

/// <summary>Error que devolvió la API (Code estable: "unauthorized", "key_reset", "exists"…).</summary>
public sealed class ApiException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

/// <summary>Cliente HTTP de la API de sincronización (POST api.php?a=acción con JSON).</summary>
public sealed class ApiClient : IDisposable
{
    // Conexiones reutilizadas: el servidor (nginx) cierra las inactivas a los ~60 s, y la sincronización
    // corre cada 60 s. Si se reusa una que el servidor justo cerró, el pedido falla ("An error occurred while
    // sending the request"). Con 20 s de inactividad máxima, Melon abre una nueva antes de que pase eso.
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(20),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        ConnectTimeout = TimeSpan.FromSeconds(20),
    })
    { Timeout = TimeSpan.FromSeconds(60) };

    private readonly string _base;

    public ApiClient(string baseUrl) => _base = baseUrl.TrimEnd('/');

    public string? Token { get; set; }

    /// <summary>Mensaje con la causa de fondo (el de HttpRequestException solo dice "error al enviar").</summary>
    private static string Describe(HttpRequestException ex)
    {
        var inner = ex.InnerException;
        while (inner?.InnerException != null && inner is not System.Net.Sockets.SocketException) inner = inner.InnerException;
        return inner == null ? ex.Message : $"{ex.Message} ({inner.Message})";
    }

    public async Task<JsonObject> CallAsync(string action, object? body = null, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_base}/api.php?a={action}")
        {
            // Cuerpo en memoria con Content-Length: JsonContent manda "Transfer-Encoding: chunked",
            // y el WAF de aaPanel lo toma como ataque y bloquea la IP.
            Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body ?? new { }))
            {
                Headers = { ContentType = new("application/json") { CharSet = "utf-8" } },
            },
        };
        if (Token != null)
        {
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Token);
            req.Headers.TryAddWithoutValidation("X-Melon-Token", Token); // por si el servidor no pasa Authorization
        }
        req.Headers.UserAgent.ParseAdd($"Melon/{typeof(ApiClient).Assembly.GetName().Version?.ToString(3)}");

        HttpResponseMessage res;
        try { res = await Http.SendAsync(req, ct).ConfigureAwait(false); }
        catch (HttpRequestException ex) { throw new ApiException(0, "offline", "No se pudo conectar con el servidor: " + Describe(ex)); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new ApiException(0, "offline", "El servidor no respondió a tiempo."); }

        using (res)
        {
            var text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            JsonObject? json = null;
            try { json = JsonNode.Parse(text) as JsonObject; } catch (JsonException) { }
            if (json == null)
                throw new ApiException((int)res.StatusCode, "bad_response",
                    $"Respuesta inesperada del servidor (HTTP {(int)res.StatusCode}). ¿Es correcta la dirección de la API?");
            if (json["ok"]?.GetValue<bool>() != true)
                throw new ApiException((int)res.StatusCode, json["error"]?.GetValue<string>() ?? "error",
                    json["message"]?.GetValue<string>() ?? "Error del servidor.");
            return json;
        }
    }

    public void Dispose() { }
}
