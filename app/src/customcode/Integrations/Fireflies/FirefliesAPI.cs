namespace Closeveo;

using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Linq;

public class FirefliesApi
{
    private static readonly HttpClient _defaultHttpClient = new HttpClient
    {
        BaseAddress = new Uri("https://api.fireflies.ai")
    };

    private readonly HttpClient _httpClient;

    private static readonly JsonSerializerOptions _jsonOptions = new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true
    };

    public FirefliesApi(HttpClient httpClient = null)
    {
        _httpClient = httpClient ?? _defaultHttpClient;
    }

    public TResponse Execute<TResponse>(string bearerToken, string query, object variables = null)
    {
        var task = ExecuteAsync<TResponse>(bearerToken, query, variables);
        return task.GetAwaiter().GetResult();
    }

    private async Task<TResponse> ExecuteAsync<TResponse>(
        string bearerToken,
        string query,
        object variables = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);

        var payload = new { query, variables };
        var json = JsonSerializer.Serialize(payload);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        using var response = await _httpClient.SendAsync(request);
        var responseJson = await response.Content.ReadAsStringAsync();

        GraphQLWrapper<object> wrapper = null;
        try
        {
            wrapper = JsonSerializer.Deserialize<GraphQLWrapper<object>>(responseJson, _jsonOptions);
        }
        catch (JsonException)
        {
        }

        if (wrapper?.Errors?.Any(e => e.Extensions?.Code == "auth_failed") == true)
        {
            throw new UnauthorizedAccessException("Fireflies API key is invalid or expired.");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"HTTP {(int)response.StatusCode} ({response.ReasonPhrase}): {responseJson}");
        }

        var typedWrapper = JsonSerializer.Deserialize<GraphQLWrapper<TResponse>>(responseJson, _jsonOptions);
        if (typedWrapper?.Errors?.Length > 0)
            throw new Exception(string.Join(", ", typedWrapper.Errors.Select(e => e.Message)));

        if (typedWrapper == null || typedWrapper.Data == null)
            throw new InvalidOperationException(
                $"Fireflies returned no data for this query (HTTP {(int)response.StatusCode}). Response: {Truncate(responseJson, 500)}");

        return typedWrapper.Data;
    }

    private static string Truncate(string value, int max)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= max)
            return value ?? "";

        return value.Substring(0, max) + "…";
    }

    private class GraphQLWrapper<T>
    {
        public T Data { get; set; }
        public GraphQLError[] Errors { get; set; }
    }

    private class GraphQLError
    {
        public string Message { get; set; }
        public bool Friendly { get; set; }
        public ErrorExtensions Extensions { get; set; }
    }

    private class ErrorExtensions
    {
        public string Code { get; set; }
    }
}
