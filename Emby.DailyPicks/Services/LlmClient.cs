using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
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
        public int StatusCode { get; set; }
    }

    /// <summary>
    /// Hardened OpenAI-compatible HTTP client supporting:
    /// - Chat Completions (/v1/chat/completions) &amp; Responses API (/v1/responses) with smart protocol-mismatch fallback
    /// - Optional /v1/embeddings batch endpoint
    /// - Keyless local Ollama / vLLM gateways
    /// - Strict URI validation (blocks non-HTTP, query/fragment/userinfo bypass, cloud metadata SSRF, redirects)
    /// - Bounded response reads &amp; secret scrubbing in error messages
    /// </summary>
    public static class LlmClient
    {
        private const int MaxResponseBytes = 2 * 1024 * 1024; // 2 MB cap for chat/completions
        private const int MaxEmbeddingResponseBytes = 8 * 1024 * 1024; // 8 MB cap for embedding batches

        private static readonly HttpClient SharedHttp = new HttpClient(
            new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromMinutes(3),
        };

        private static readonly Regex SecretQueryRe =
            new Regex(@"([?&](?:api[_-]?key|key|token|secret)=)[^&\s]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static bool IsConfigured(LlmSettings settings)
        {
            return settings != null
                   && settings.Enabled
                   && !string.IsNullOrWhiteSpace(settings.ApiBaseUrl);
        }

        public static bool TryValidateBaseUrl(string rawUrl, out Uri validatedUri, out string error)
        {
            validatedUri = null;
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(rawUrl))
            {
                error = "未配置 API Base URL";
                return false;
            }

            if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
            {
                error = "API Base URL 格式无效";
                return false;
            }

            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                error = "仅支持 http:// 或 https:// 协议";
                return false;
            }

            if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            {
                error = "API Base URL 不允许包含用户名密码、查询参数(?...)或片段(#...)";
                return false;
            }

            if (IsBlockedMetadataHost(uri.Host))
            {
                error = "已拦截不安全的云元数据或零地址目标";
                return false;
            }

            validatedUri = uri;
            return true;
        }

        public static async Task<LlmCallResult> CompleteAsync(
            LlmSettings settings,
            string systemPrompt,
            string userPrompt,
            CancellationToken cancellationToken)
        {
            if (settings == null)
            {
                return new LlmCallResult { Success = false, Error = "未配置 LLM" };
            }

            if (!TryValidateBaseUrl(settings.ApiBaseUrl, out var baseUri, out var valErr))
            {
                return new LlmCallResult { Success = false, Error = string.IsNullOrEmpty(valErr) ? "未配置 LLM" : valErr };
            }

            if (!await ValidateResolvedHostAsync(baseUri.Host, blockPrivateAndLoopback: false).ConfigureAwait(false))
            {
                return new LlmCallResult { Success = false, Error = "目标域名解析到不安全的云元数据或零地址" };
            }

            var model = string.IsNullOrWhiteSpace(settings.Model) ? "gpt-4o-mini" : settings.Model.Trim();
            var style = (settings.ApiStyle ?? "auto").Trim().ToLowerInvariant();
            var apiKey = (settings.ApiKey ?? string.Empty).Trim();
            var timeoutSec = Math.Max(15, Math.Min(180, settings.TimeoutSeconds > 0 ? settings.TimeoutSeconds : 90));

            var path = baseUri.AbsolutePath.TrimEnd('/');
            var attempts = new List<(string Mode, string Url)>();
            if (style == "responses" || path.EndsWith("/responses", StringComparison.OrdinalIgnoreCase))
            {
                attempts.Add(("responses", ResolveEndpointUrl(baseUri, "/responses")));
            }
            else if (style == "chat" || path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            {
                attempts.Add(("chat", ResolveEndpointUrl(baseUri, "/chat/completions")));
            }
            else
            {
                attempts.Add(("chat", ResolveEndpointUrl(baseUri, "/chat/completions")));
                attempts.Add(("responses", ResolveEndpointUrl(baseUri, "/responses")));
            }

            string lastError = string.Empty;
            var lastStatus = 0;
            foreach (var (mode, url) in attempts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
                    var res = mode == "responses"
                        ? await PostResponsesAsync(url, apiKey, model, systemPrompt, userPrompt, cts.Token, cancellationToken).ConfigureAwait(false)
                        : await PostChatAsync(url, apiKey, model, systemPrompt, userPrompt, cts.Token, cancellationToken).ConfigureAwait(false);

                    if (res.Success)
                    {
                        return res;
                    }

                    lastStatus = res.StatusCode;
                    lastError = $"[{mode} {SanitizeUrl(url)}] {SanitizeError(res.Error, apiKey)}";

                    // Only fall back to second protocol on explicit protocol-mismatch HTTP statuses
                    if (!ShouldFallbackToAlternateStyle(res.StatusCode))
                    {
                        break;
                    }
                }
            }

            return new LlmCallResult { Success = false, StatusCode = lastStatus, Error = lastError };
        }

        public static async Task<List<float[]>> EmbedBatchAsync(
            LlmSettings settings,
            IReadOnlyList<string> inputs,
            CancellationToken cancellationToken)
        {
            if (settings == null || inputs == null || inputs.Count == 0)
            {
                return null;
            }

            if (!TryValidateBaseUrl(settings.ApiBaseUrl, out var baseUri, out _))
            {
                return null;
            }

            if (!await ValidateResolvedHostAsync(baseUri.Host, blockPrivateAndLoopback: false).ConfigureAwait(false))
            {
                return null;
            }

            var model = !string.IsNullOrWhiteSpace(settings.EmbeddingModel)
                ? settings.EmbeddingModel.Trim()
                : "text-embedding-3-small";
            var apiKey = (settings.ApiKey ?? string.Empty).Trim();
            var url = ResolveEndpointUrl(baseUri, "/embeddings");

            var sb = new StringBuilder(inputs.Count * 128);
            sb.Append("{\"model\":").Append(LlmCurator.JsonString(model)).Append(",\"input\":[");
            for (var i = 0; i < inputs.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(LlmCurator.JsonString(inputs[i] ?? string.Empty));
            }

            sb.Append("]}");

            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                cts.CancelAfter(TimeSpan.FromSeconds(30));
                var (ok, _, text) = await SendJsonPostAsync(url, apiKey, sb.ToString(), cts.Token, cancellationToken, MaxEmbeddingResponseBytes).ConfigureAwait(false);
                if (!ok || string.IsNullOrWhiteSpace(text))
                {
                    return null;
                }

                return ParseEmbeddingsResponse(text, inputs.Count);
            }
        }

        internal static List<float[]> ParseEmbeddingsResponse(string json, int expectedCount)
        {
            var root = LlmCurator.MiniJson.Parse(json) as Dictionary<string, object>;
            if (root == null || !root.TryGetValue("data", out var dataObj) || !(dataObj is List<object> dataList) || dataList.Count == 0)
            {
                return null;
            }

            var indexed = new Dictionary<int, float[]>();
            var fallbackIdx = 0;
            foreach (var entry in dataList)
            {
                if (!(entry is Dictionary<string, object> d)) continue;
                if (!d.TryGetValue("embedding", out var embObj) || !(embObj is List<object> nums) || nums.Count == 0) continue;

                var idx = fallbackIdx++;
                if (d.TryGetValue("index", out var idxObj) && idxObj != null &&
                    int.TryParse(Convert.ToString(idxObj, CultureInfo.InvariantCulture), out var parsedIdx))
                {
                    idx = parsedIdx;
                }

                var vec = new float[nums.Count];
                double normSq = 0;
                var valid = true;
                for (var i = 0; i < nums.Count; i++)
                {
                    if (!TryConvertFloat(nums[i], out var v))
                    {
                        valid = false;
                        break;
                    }

                    vec[i] = v;
                    normSq += v * v;
                }

                if (!valid) continue;

                if (normSq > 1e-12)
                {
                    var inv = (float)(1.0 / Math.Sqrt(normSq));
                    for (var i = 0; i < vec.Length; i++) vec[i] *= inv;
                }

                indexed[idx] = vec;
            }

            var result = new List<float[]>(expectedCount);
            for (var i = 0; i < expectedCount; i++)
            {
                result.Add(indexed.TryGetValue(i, out var v) ? v : null);
            }

            return result;
        }

        private static bool TryConvertFloat(object val, out float result)
        {
            result = 0f;
            if (val == null) return false;
            if (val is double d && !double.IsNaN(d) && !double.IsInfinity(d)) { result = (float)d; return true; }
            if (val is long l) { result = l; return true; }
            if (val is int i) { result = i; return true; }
            if (val is float f && !float.IsNaN(f) && !float.IsInfinity(f)) { result = f; return true; }
            return float.TryParse(Convert.ToString(val, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out result)
                   && !float.IsNaN(result) && !float.IsInfinity(result);
        }

        public static async Task<bool> ValidateResolvedHostAsync(string host, bool blockPrivateAndLoopback)
        {
            if (IsBlockedMetadataHost(host)) return false;
            var h = host.Trim().Trim('[', ']');
            if (IPAddress.TryParse(h, out var directIp))
            {
                return !IsBlockedIp(directIp, blockPrivateAndLoopback);
            }

            try
            {
                var addrs = await Dns.GetHostAddressesAsync(h).ConfigureAwait(false);
                if (addrs == null || addrs.Length == 0) return false;
                foreach (var ip in addrs)
                {
                    if (IsBlockedIp(ip, blockPrivateAndLoopback)) return false;
                }

                return true;
            }
            catch
            {
                // If DNS fails here, let the actual HTTP call fail with normal connectivity error
                return !blockPrivateAndLoopback;
            }
        }

        private static bool ShouldFallbackToAlternateStyle(int statusCode)
        {
            return statusCode == 400 || statusCode == 404 || statusCode == 405 || statusCode == 422 || statusCode == 501;
        }

        internal static string ResolveEndpointUrl(Uri baseUri, string targetSuffix)
        {
            var path = baseUri.AbsolutePath.TrimEnd('/');
            if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            {
                path = path.Substring(0, path.Length - "/chat/completions".Length);
            }
            else if (path.EndsWith("/responses", StringComparison.OrdinalIgnoreCase))
            {
                path = path.Substring(0, path.Length - "/responses".Length);
            }
            else if (path.EndsWith("/embeddings", StringComparison.OrdinalIgnoreCase))
            {
                path = path.Substring(0, path.Length - "/embeddings".Length);
            }

            string finalPath;
            if (path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            {
                finalPath = path + targetSuffix;
            }
            else
            {
                finalPath = path + "/v1" + targetSuffix;
            }

            var builder = new UriBuilder(baseUri.Scheme, baseUri.Host, baseUri.IsDefaultPort ? -1 : baseUri.Port, finalPath);
            return builder.Uri.ToString();
        }

        private static bool IsBlockedMetadataHost(string host)
        {
            if (string.IsNullOrWhiteSpace(host)) return true;
            var h = host.Trim().Trim('[', ']').ToLowerInvariant();
            if (h == "0.0.0.0" || h == "metadata.google.internal" || h == "metadata.goog")
            {
                return true;
            }

            if (IPAddress.TryParse(h, out var ip))
            {
                return IsBlockedIp(ip, blockPrivateAndLoopback: false);
            }

            return false;
        }

        internal static bool IsBlockedIp(IPAddress ip, bool blockPrivateAndLoopback)
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            var bytes = ip.GetAddressBytes();
            if (ip.AddressFamily == AddressFamily.InterNetwork && bytes.Length == 4)
            {
                if (bytes[0] == 0) return true;
                if (bytes[0] == 169 && bytes[1] == 254) return true;
                if (blockPrivateAndLoopback)
                {
                    if (bytes[0] == 127) return true;
                    if (bytes[0] == 10) return true;
                    if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return true;
                    if (bytes[0] == 192 && bytes[1] == 168) return true;
                    if (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127) return true; // CGNAT
                }
            }
            else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (ip.IsIPv6LinkLocal || ip.Equals(IPAddress.IPv6Any)) return true;
                if (blockPrivateAndLoopback)
                {
                    if (IPAddress.IsLoopback(ip)) return true;
                    if (bytes.Length >= 1 && (bytes[0] & 0xFE) == 0xFC) return true; // fc00::/7 ULA
                }
            }

            return false;
        }

        private static async Task<LlmCallResult> PostChatAsync(
            string url,
            string apiKey,
            string model,
            string systemPrompt,
            string userPrompt,
            CancellationToken timeoutCt,
            CancellationToken callerCt)
        {
            var body = "{"
                + $"\"model\":{LlmCurator.JsonString(model)},"
                + "\"temperature\":0.65,"
                + "\"messages\":["
                + $"{{\"role\":\"system\",\"content\":{LlmCurator.JsonString(systemPrompt)}}},"
                + $"{{\"role\":\"user\",\"content\":{LlmCurator.JsonString(userPrompt)}}}"
                + "]}";

            var (ok, statusCode, text) = await SendJsonPostAsync(url, apiKey, body, timeoutCt, callerCt).ConfigureAwait(false);
            if (!ok)
            {
                return new LlmCallResult { Success = false, StatusCode = statusCode, EndpointUsed = SanitizeUrl(url), Error = $"HTTP {statusCode}: {TrimErr(text)}" };
            }

            var content = ExtractChatContent(text);
            if (string.IsNullOrWhiteSpace(content))
            {
                return new LlmCallResult { Success = false, StatusCode = statusCode, EndpointUsed = SanitizeUrl(url), Error = "模型返回空内容" };
            }

            return new LlmCallResult { Success = true, StatusCode = statusCode, EndpointUsed = SanitizeUrl(url), Content = content.Trim() };
        }

        private static async Task<LlmCallResult> PostResponsesAsync(
            string url,
            string apiKey,
            string model,
            string systemPrompt,
            string userPrompt,
            CancellationToken timeoutCt,
            CancellationToken callerCt)
        {
            var body = "{"
                + $"\"model\":{LlmCurator.JsonString(model)},"
                + $"\"instructions\":{LlmCurator.JsonString(systemPrompt)},"
                + $"\"input\":{LlmCurator.JsonString(userPrompt)}"
                + "}";

            var (ok, statusCode, text) = await SendJsonPostAsync(url, apiKey, body, timeoutCt, callerCt).ConfigureAwait(false);
            if (!ok)
            {
                return new LlmCallResult { Success = false, StatusCode = statusCode, EndpointUsed = SanitizeUrl(url), Error = $"HTTP {statusCode}: {TrimErr(text)}" };
            }

            var content = ExtractResponsesContent(text);
            if (string.IsNullOrWhiteSpace(content))
            {
                return new LlmCallResult { Success = false, StatusCode = statusCode, EndpointUsed = SanitizeUrl(url), Error = "模型返回空内容" };
            }

            return new LlmCallResult { Success = true, StatusCode = statusCode, EndpointUsed = SanitizeUrl(url), Content = content.Trim() };
        }

        private static async Task<(bool Ok, int StatusCode, string Body)> SendJsonPostAsync(
            string url,
            string apiKey,
            string jsonBody,
            CancellationToken timeoutCt,
            CancellationToken callerCt,
            int maxResponseBytes = MaxResponseBytes)
        {
            try
            {
                using (var req = new HttpRequestMessage(HttpMethod.Post, url))
                {
                    if (!string.IsNullOrWhiteSpace(apiKey))
                    {
                        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                    }

                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    req.Headers.ConnectionClose = true;
                    req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

                    using (var resp = await SharedHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCt).ConfigureAwait(false))
                    {
                        var text = await ReadBoundedStringAsync(resp.Content, maxResponseBytes, timeoutCt).ConfigureAwait(false);
                        return (resp.IsSuccessStatusCode, (int)resp.StatusCode, text);
                    }
                }
            }
            catch (OperationCanceledException) when (callerCt.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return (false, 0, "请求超时");
            }
            catch (Exception ex)
            {
                var detail = ex.InnerException != null ? $"{ex.Message} ({ex.InnerException.Message})" : ex.Message;
                return (false, 0, SanitizeError(detail, apiKey));
            }
        }

        internal static async Task<string> ReadBoundedStringAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken = default)
        {
            if (content == null) return string.Empty;
            using (var stream = await content.ReadAsStreamAsync().ConfigureAwait(false))
            using (cancellationToken.Register(() => { try { stream.Dispose(); } catch { } }))
            using (var ms = new MemoryStream())
            {
                var buffer = new byte[8192];
                var total = 0;
                int read;
                while ((read = await stream.ReadAsync(buffer, 0, Math.Min(buffer.Length, maxBytes - total), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    ms.Write(buffer, 0, read);
                    total += read;
                    if (total >= maxBytes) break;
                }

                return Encoding.UTF8.GetString(ms.ToArray());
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

        public static string SanitizeUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return string.Empty;
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                return $"{uri.Scheme}://{uri.Host}{(uri.IsDefaultPort ? "" : ":" + uri.Port)}{uri.AbsolutePath}";
            }

            return SecretQueryRe.Replace(url, "$1***");
        }

        public static string SanitizeError(string message, string secret = null)
        {
            if (string.IsNullOrWhiteSpace(message)) return string.Empty;
            var cleaned = SecretQueryRe.Replace(message, "$1***");
            if (!string.IsNullOrWhiteSpace(secret) && secret.Length >= 6)
            {
                cleaned = cleaned.Replace(secret, "***");
            }

            return cleaned;
        }

        private static string TrimErr(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return string.Empty;
            var t = s.Replace("\r", " ").Replace("\n", " ").Trim();
            return t.Length <= 160 ? t : t.Substring(0, 160) + "...";
        }
    }
}
