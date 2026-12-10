using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FreeFlow.Services;

/// <summary>Typed API failure so callers can distinguish auth/rate-limit/timeout from "no speech".</summary>
public class GroqException : Exception
{
    public HttpStatusCode? StatusCode { get; }

    public GroqException(string message, HttpStatusCode? statusCode = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

public class GroqClient
{
    // One shared client for the life of the process (per-dictation clients exhaust sockets).
    private static readonly HttpClient SharedClient = new HttpClient
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    private const string BaseUrl = "https://api.groq.com/openai/v1";
    private const int RequestTimeoutSeconds = 20;

    private readonly string _apiKey;

    public GroqClient(string apiKey)
    {
        _apiKey = apiKey?.Trim() ?? "";
    }

    /// <summary>Lightweight key check (GET /models), mirroring the Mac setup flow.</summary>
    public static async Task<bool> ValidateApiKeyAsync(string apiKey)
    {
        apiKey = apiKey?.Trim() ?? "";
        if (string.IsNullOrEmpty(apiKey)) return false;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/models");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            using var response = await SharedClient.SendAsync(request, cts.Token);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationTokenSource timeoutCts)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        try
        {
            return await SharedClient.SendAsync(request, timeoutCts.Token);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            throw new GroqException($"Request timed out after {RequestTimeoutSeconds}s.");
        }
        catch (HttpRequestException ex)
        {
            throw new GroqException($"Network error contacting Groq: {ex.Message}", inner: ex);
        }
    }

    private static async Task ThrowIfFailedAsync(HttpResponseMessage response, string operation)
    {
        if (response.IsSuccessStatusCode) return;

        var error = await response.Content.ReadAsStringAsync();
        if (error.Length > 500) error = error.Substring(0, 500);
        LogService.Write($"{operation} failed: {(int)response.StatusCode} {response.StatusCode} - {error}");
        throw new GroqException($"{operation} failed ({(int)response.StatusCode} {response.StatusCode}). {error}", response.StatusCode);
    }

    public async Task<string> TranscribeAsync(string filePath)
    {
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(RequestTimeoutSeconds));
        using var content = new MultipartFormDataContent();
        var fileBytes = await File.ReadAllBytesAsync(filePath, timeoutCts.Token);
        var fileContent = new ByteArrayContent(fileBytes);
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("audio/wav");
        content.Add(fileContent, "file", Path.GetFileName(filePath));
        content.Add(new StringContent("whisper-large-v3"), "model");

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/audio/transcriptions")
        {
            Content = content
        };
        using var response = await SendAsync(request, timeoutCts);
        await ThrowIfFailedAsync(response, "Transcription");

        var json = await response.Content.ReadAsStringAsync(timeoutCts.Token);
        var result = JsonConvert.DeserializeObject<JObject>(json);
        return result?["text"]?.ToString() ?? "";
    }

    public async Task<string> PostProcessAsync(string transcript, string contextSummary, string? screenshotBase64 = null, string customVocabulary = "")
    {
        var model = "meta-llama/llama-4-scout-17b-16e-instruct"; // Consistent with macOS version

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(RequestTimeoutSeconds));

        var vocabularyPrompt = "";
        var normalizedVocabulary = NormalizeVocabulary(customVocabulary);
        if (!string.IsNullOrEmpty(normalizedVocabulary))
        {
            vocabularyPrompt = $"\n\nThe following vocabulary must be treated as high-priority terms while rewriting. Use these spellings exactly in the output when relevant:\n{normalizedVocabulary}";
        }

        var imagePrompt = !string.IsNullOrEmpty(screenshotBase64)
            ? "\n- You may also receive a screenshot of the active window. Use it only to correct the spelling of names/terms the speaker already said; never add content from the screenshot that was not spoken."
            : "";

        var systemPrompt = $@"You are a dictation post-processor. You receive raw speech-to-text output and return clean text ready to be typed into an application.

Your job:
- Remove filler words (um, uh, you know, like) unless they carry meaning.
- Fix spelling, grammar, and punctuation errors.
- When the transcript already contains a word that is a close misspelling of a name or term from the context or custom vocabulary, correct the spelling. Never insert names or terms from context that the speaker did not say.
- Preserve the speaker's intent, tone, and meaning exactly.{imagePrompt}

Output rules:
- Return ONLY the cleaned transcript text, nothing else.
- If the transcription is empty, return exactly: EMPTY
- Do not add words, names, or content that are not in the transcription. The context is only for correcting spelling of words already spoken.
- Do not change the meaning of what was said.{vocabularyPrompt}";

        var userMessageContent = new JArray();
        userMessageContent.Add(new JObject
        {
            ["type"] = "text",
            ["text"] = $"Instructions: Clean up this RAW_TRANSCRIPTION. Return EMPTY if there should be no result.\n\nCONTEXT: \"{contextSummary}\"\n\nRAW_TRANSCRIPTION: \"{transcript}\""
        });

        if (!string.IsNullOrEmpty(screenshotBase64))
        {
            userMessageContent.Add(new JObject
            {
                ["type"] = "image_url",
                ["image_url"] = new JObject
                {
                    ["url"] = $"data:image/jpeg;base64,{screenshotBase64}"
                }
            });
        }

        var payload = new JObject
        {
            ["model"] = model,
            ["temperature"] = 0.0,
            ["messages"] = new JArray
            {
                new JObject { ["role"] = "system", ["content"] = systemPrompt },
                new JObject { ["role"] = "user", ["content"] = userMessageContent }
            }
        };

        var content = new StringContent(payload.ToString(), Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/chat/completions")
        {
            Content = content
        };
        using var response = await SendAsync(request, timeoutCts);
        await ThrowIfFailedAsync(response, "Post-processing");

        var json = await response.Content.ReadAsStringAsync(timeoutCts.Token);
        var result = JsonConvert.DeserializeObject<JObject>(json);
        var cleaned = result?["choices"]?[0]?["message"]?["content"]?.ToString()?.Trim() ?? "";

        if (cleaned == "EMPTY") return "";

        // Strip quotes if LLM added them
        if (cleaned.StartsWith("\"") && cleaned.EndsWith("\"") && cleaned.Length > 1)
        {
            cleaned = cleaned.Substring(1, cleaned.Length - 2).Trim();
        }

        return cleaned;
    }

    /// <summary>Split on newlines/commas/semicolons, trim, dedupe (case-insensitive) — parity with macOS.</summary>
    private static string NormalizeVocabulary(string? rawVocabulary)
    {
        if (string.IsNullOrWhiteSpace(rawVocabulary)) return "";

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var terms = rawVocabulary
            .Split(new[] { '\n', '\r', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim())
            .Where(t => t.Length > 0 && seen.Add(t));

        return string.Join(", ", terms);
    }
}
