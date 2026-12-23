using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Soenneker.Utils.Yaml.Abstract;

namespace Soenneker.NewYorkFed.Runners.OpenApiClient.Utils;

internal sealed class ReferenceSource(ILogger<ReferenceSource> logger, IConfiguration configuration, IYamlUtil yaml)
{
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All
    })
    {
        DefaultRequestHeaders =
        {
            { "Accept", "application/json, application/yaml, text/yaml, */*" }
        },
        Timeout = TimeSpan.FromSeconds(30),
        MaxResponseContentBufferSize = 32 * 1024 * 1024
    };

    internal async Task<JsonObject> Load(CancellationToken token)
    {
        var endpoint = new Uri(configuration["NewYorkFed:ClientGenerationUrl"] ?? "https://markets.newyorkfed.org/static/docs/markets-api.yml");
        return Parse(await Get(endpoint, token));
    }

    internal JsonObject Parse(string text)
    {
        // Accept either representation if the provider changes the content type.
        string input = text.TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
        string? json = input.StartsWith('{') ? input : yaml.YamlToJson(input);
        if (string.IsNullOrEmpty(json) || JsonNode.Parse(json) is not JsonObject spec)
            throw new InvalidDataException("Expected an OpenAPI object.");
        // The provider mixes Swagger 2 media declarations with OpenAPI 3.
        spec.Remove("schemes");
        Normalize(spec);
        return spec;
    }

    private static void Normalize(JsonNode? node)
    {
        if (node is JsonArray list)
        {
            foreach (var item in list)
                Normalize(item);
        }
        if (node is not JsonObject obj)
            return;
        if (obj["responses"] is JsonObject)
            obj.Remove("produces");
        if (obj["content"] is JsonObject content)
            foreach (var pair in content)
                if (pair.Value is JsonObject media && media["type"] is JsonValue && media["schema"] == null)
                {
                    var schema = new JsonObject();
                    foreach (string key in new[] { "type", "format" })
                        if (media[key] is JsonNode value && media.Remove(key))
                            schema[key] = value;
                    media["schema"] = schema;
                }
        if (obj["discriminator"] is JsonObject discriminator && discriminator["propertyName"] is JsonValue field)
        {
            var required = (obj["required"] ??= new JsonArray()).AsArray();
            if (!System.Linq.Enumerable.Any(required, value => value?.ToString() == field.ToString()))
                required.Add((JsonNode)field.DeepClone());
        }
        foreach (var child in obj)
            Normalize(child.Value);
    }

    private async Task<string> Get(Uri uri, CancellationToken token)
    {
        for (int attempt = 1; ; attempt++)
        {
            TimeSpan delay = TimeSpan.FromSeconds(Math.Pow(2, attempt) + Random.Shared.NextDouble());
            try
            {
                using HttpResponseMessage response = await Client.GetAsync(uri, token);
                if (response.Headers.RetryAfter is { } retry)
                    delay = retry.Delta ?? retry.Date - DateTimeOffset.UtcNow ?? delay;
                response.EnsureSuccessStatusCode();
                string text = await response.Content.ReadAsStringAsync(token);
                if (string.IsNullOrWhiteSpace(text) || text.TrimStart().StartsWith('<'))
                    throw new InvalidDataException($"Incomplete documentation at {uri}.");
                return text;
            }
            catch (Exception e) when (attempt < 4 && !token.IsCancellationRequested && e is
                (HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError }
                or TaskCanceledException or InvalidDataException))
            {
                if (delay > TimeSpan.FromMinutes(2))
                    throw;
                logger.LogWarning(e, "Retrying {Page} after attempt {Attempt}", uri, attempt);
                await Task.Delay(delay > TimeSpan.Zero ? delay : TimeSpan.FromSeconds(1), token);
            }
        }
    }
}








