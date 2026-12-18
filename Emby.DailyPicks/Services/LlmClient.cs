using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Emby.DailyPicks.Configuration;
using Emby.DailyPicks.Engine;

namespace Emby.DailyPicks.Services
{
    public class LlmCallResult
    {
        public bool Success { get; set; }
        public string Content { get; set; } = string.Empty;
        public string EndpointUsed { get; set; } = string.Empty;
        public string Error { get; set; } = string.Empty;
    }

    /// <summary>
    /// Universal OpenAI-compatible HTTP client supporting both Chat Completions (/v1/chat/completions)
    /// and OpenAI Responses API (/v1/responses), with automatic protocol fallback.
    /// </summary>
    public static class LlmClient
    {
        private static readonly HttpClient SharedHttp = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(3),
        };

        public static bool IsConfigured(LlmSettings settings)
        {
            return settings != null
                   && settings.Enabled
                   && !string.IsNullOrWhiteSpace(settings.ApiBaseUrl)
                   && !string.IsNullOrWhiteSpace(settings.ApiKey);
        }

        public static async Task<LlmCallResult> CompleteAsync(
            LlmSettings settings,
            string systemPrompt,
            string userPrompt,
            CancellationToken cancellationToken)
        {
            if (settings == null || string.IsNullOrWhiteSpace(settings.ApiBaseUrl) || string.IsNullOrWhiteSpace(settings.ApiKey))
            {
                return new LlmCallResult { Success = false, Error = "未配置 LLM ApiBaseUrl 或 ApiKey" };
            }

            var model = string.IsNullOrWhiteSpace(settings.Model) ? "gpt-4o-mini" : settings.Model.Trim();
            var style = (settings.ApiStyle ?? "auto").Trim().ToLowerInvariant();
            var baseUrl = settings.ApiBaseUrl.Trim().TrimEnd('/');
            var timeoutSec = Math.Max(15, Math.Min(180, settings.TimeoutSeconds > 0 ? settings.TimeoutSeconds : 90));

            var attempts = new List<(string Mode, string Url)>();
            if (style == "responses" || baseUrl.EndsWith("/responses", StringComparison.OrdinalIgnoreCase))
            {
                attempts.Add(("responses", ResolveResponsesUrl(baseUrl)));
            }
            else if (style == "chat" || baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            {
                attempts.Add(("chat", ResolveChatUrl(baseUrl)));
            }
            else
            {
                // Auto mode: try standard /v1/chat/completions first, then /v1/responses
                attempts.Add(("chat", ResolveChatUrl(baseUrl)));
                attempts.Add(("responses", ResolveResponsesUrl(baseUrl)));
            }

            string lastError = string.Empty;
            foreach (var (mode, url) in attempts)
            {
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
                    var res = mode == "responses"
                        ? await PostResponsesAsync(url, settings.ApiKey.Trim(), model, systemPrompt, userPrompt, cts.Token).ConfigureAwait(false)
                        : await PostChatAsync(url, settings.ApiKey.Trim(), model, systemPrompt, userPrompt, cts.Token).ConfigureAwait(false);

                    if (res.Success)
                    {
                        return res;
                    }

                    lastError = $"[{mode} {url}] {res.Error}";
                }
            }

            return new LlmCallResult { Success = false, Error = lastError };
        }

        private static string ResolveChatUrl(string baseUrl)
        {
            if (baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) return baseUrl;
            if (baseUrl.EndsWith("/responses", StringComparison.OrdinalIgnoreCase))
                return baseUrl.Substring(0, baseUrl.Length - "/responses".Length) + "/chat/completions";
            if (baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) return baseUrl + "/chat/completions";
            return baseUrl + "/v1/chat/completions";
        }

        private static string ResolveResponsesUrl(string baseUrl)
        {
            if (baseUrl.EndsWith("/responses", StringComparison.OrdinalIgnoreCase)) return baseUrl;
            if (baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
                return baseUrl.Substring(0, baseUrl.Length - "/chat/completions".Length) + "/responses";
            if (baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) return baseUrl + "/responses";
            return baseUrl + "/v1/responses";
        }

        private static async Task<LlmCallResult> PostChatAsync(
            string url,
            string apiKey,
            string model,
            string systemPrompt,
            string userPrompt,
            CancellationToken ct)
        {
            var body = "{"
                + $"\"model\":{LlmCurator.JsonString(model)},"
                + "\"temperature\":0.65,"
                + "\"messages\":["
                + $"{{\"role\":\"system\",\"content\":{LlmCurator.JsonString(systemPrompt)}}},"
                + $"{{\"role\":\"user\",\"content\":{LlmCurator.JsonString(userPrompt)}}}"
                + "]}";

            var (ok, statusCode, text) = await SendJsonPostAsync(url, apiKey, body, ct).ConfigureAwait(false);
            if (!ok)
            {
                return new LlmCallResult { Success = false, EndpointUsed = url, Error = $"HTTP {statusCode}: {TrimErr(text)}" };
            }

            var content = ExtractChatContent(text);
            if (string.IsNullOrWhiteSpace(content))
            {
                return new LlmCallResult { Success = false, EndpointUsed = url, Error = $"空响应: {TrimErr(text)}" };
            }

            return new LlmCallResult { Success = true, EndpointUsed = url, Content = content.Trim() };
        }

        private static async Task<LlmCallResult> PostResponsesAsync(
            string url,
            string apiKey,
            string model,
            string systemPrompt,
            string userPrompt,
            CancellationToken ct)
        {
            var body = "{"
                + $"\"model\":{LlmCurator.JsonString(model)},"
                + $"\"instructions\":{LlmCurator.JsonString(systemPrompt)},"
                + $"\"input\":{LlmCurator.JsonString(userPrompt)}"
                + "}";

            var (ok, statusCode, text) = await SendJsonPostAsync(url, apiKey, body, ct).ConfigureAwait(false);
            if (!ok)
            {
                return new LlmCallResult { Success = false, EndpointUsed = url, Error = $"HTTP {statusCode}: {TrimErr(text)}" };
            }

            var content = ExtractResponsesContent(text);
            if (string.IsNullOrWhiteSpace(content))
            {
                return new LlmCallResult { Success = false, EndpointUsed = url, Error = $"空响应: {TrimErr(text)}" };
            }

            return new LlmCallResult { Success = true, EndpointUsed = url, Content = content.Trim() };
        }

        private static async Task<(bool Ok, int StatusCode, string Body)> SendJsonPostAsync(
            string url,
            string apiKey,
            string jsonBody,
            CancellationToken ct)
        {
            try
            {
                using (var req = new HttpRequestMessage(HttpMethod.Post, url))
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

                    using (var resp = await SharedHttp.SendAsync(req, ct).ConfigureAwait(false))
                    {
                        var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        return (resp.IsSuccessStatusCode, (int)resp.StatusCode, text);
                    }
                }
            }
            catch (Exception ex)
            {
                return (false, 0, ex.Message);
            }
        }

        internal static string ExtractChatContent(string json)
        {
            var root = LlmCurator.MiniJson.Parse(json) as Dictionary<string, object>;
            if (root == null) return string.Empty;
            if (root.TryGetValue("choices", out var choicesObj) && choicesObj is List<object> choices && choices.Count > 0)
            {
                if (choices[0] is Dictionary<string, object> first &&
                    first.TryGetValue("message", out var msgObj) &&
                    msgObj is Dictionary<string, object> msg &&
                    msg.TryGetValue("content", out var contentObj) &&
                    contentObj is string s)
                {
                    return s;
                }
            }

            return string.Empty;
        }

        internal static string ExtractResponsesContent(string json)
        {
            var root = LlmCurator.MiniJson.Parse(json) as Dictionary<string, object>;
            if (root == null) return string.Empty;

            if (root.TryGetValue("output_text", out var topObj) && topObj is string top && !string.IsNullOrWhiteSpace(top))
            {
                return top;
            }

            if (root.TryGetValue("output", out var outObj) && outObj is List<object> outputList)
            {
                var sb = new StringBuilder();
                foreach (var itemObj in outputList)
                {
                    if (!(itemObj is Dictionary<string, object> item)) continue;
                    if (item.TryGetValue("content", out var contentObj) && contentObj is List<object> parts)
                    {
                        foreach (var partObj in parts)
                        {
                            if (partObj is Dictionary<string, object> part &&
                                part.TryGetValue("text", out var txtObj) &&
                                txtObj is string txt &&
                                !string.IsNullOrEmpty(txt))
                            {
                                sb.Append(txt);
                            }
                        }
                    }
                }

                return sb.ToString();
            }

            return string.Empty;
        }

        private static string TrimErr(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return string.Empty;
            var t = s.Replace("\r", " ").Replace("\n", " ").Trim();
            return t.Length <= 200 ? t : t.Substring(0, 200) + "...";
        }
    }
}
