using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Tidegate.Contracts;

namespace Tidegate.Desktop;

public class ApiException(string message, bool signedOut = false) : Exception(message) { public bool SignedOut { get; } = signedOut; }

/// <summary>Calls the Tidegate server's API.</summary>
public sealed class ApiClient : IDisposable
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    readonly HttpClient _http;

    public ApiClient(string address)
    {
        if (!Uri.TryCreate(address.Trim().TrimEnd('/') + "/api/", UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ApiException("Enter an address such as https://server:8750.");
        if (uri.Scheme == "http" && !uri.IsLoopback) throw new ApiException("Use https for a server on another computer. Plain http would expose the password.");
        _http = new HttpClient { BaseAddress = uri, Timeout = TimeSpan.FromSeconds(60) };
        _http.DefaultRequestHeaders.Add("X-Tidegate", "1");
    }

    public async Task<LoginResponse> SignInAsync(string password)
    {
        var r = await SendAsync<LoginResponse>(HttpMethod.Post, "login", new LoginRequest(password));
        _http.DefaultRequestHeaders.Authorization = new("Bearer", r.Token);
        return r;
    }
    public Task<T> GetAsync<T>(string path) => SendAsync<T>(HttpMethod.Get, path);
    public Task<T> SendAsync<T>(HttpMethod method, string path, object body) => SendAsync<T>(method, path, body, true)!;
    public Task DoAsync(HttpMethod method, string path, object? body = null) => SendAsync<object>(method, path, body, false);
    async Task<T> SendAsync<T>(HttpMethod method, string path) => (await SendAsync<T>(method, path, null, true))!;

    async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, bool read)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body, body.GetType(), options: Json) };
        try
        {
            using var response = await _http.SendAsync(request);
            if (response.IsSuccessStatusCode) return read ? await response.Content.ReadFromJsonAsync<T>(Json) : default;
            string? message = null;
            try { message = (await response.Content.ReadFromJsonAsync<ApiError>(Json))?.Error; } catch (JsonException) { }
            if (response.StatusCode == HttpStatusCode.TooManyRequests) message = "Too many attempts. Wait a minute.";
            throw new ApiException(message ?? $"The server answered with error {(int)response.StatusCode}.", response.StatusCode == HttpStatusCode.Unauthorized);
        }
        catch (HttpRequestException e) { throw new ApiException("The server cannot be reached. Check the address and that the Tidegate service is running.\n" + e.Message); }
        catch (TaskCanceledException) { throw new ApiException("The server did not answer in time."); }
    }
    public void Dispose() => _http.Dispose();
}
