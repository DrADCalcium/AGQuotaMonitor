using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace QuotaMonitor.Core;

public sealed partial class AgySource(Func<CancellationToken, Task<bool>>? preflight = null)
{
    private static readonly Uri OAuthProbeUri = new("https://oauth2.googleapis.com/");
    private static readonly Uri Generate204Uri = new("https://www.googleapis.com/generate_204");
    private static readonly HttpClient ProbeClient = CreateProbeClient();

    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe");

    private readonly Func<CancellationToken, Task<bool>> preflightCheck = preflight ?? ProbeConnectivityAsync;
    private Version? version;
    private DateTime versionTime;
    private string? versionPath;

    public async Task<Reading> ReadAsync(string path, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path)) return Reading.Fail(Failure.Missing);
        try
        {
            var stamp = File.GetLastWriteTimeUtc(path);
            if (version is null || versionPath != path || stamp != versionTime)
            {
                var probe = await Run(path, ["--version"], TimeSpan.FromSeconds(5), token);
                if (probe.Code != 0 || !Version.TryParse(probe.Out.Trim().TrimStart('v'), out version))
                    return Reading.Fail(Failure.Unsupported);
                versionPath = path;
                versionTime = stamp;
            }
            if (version < new Version(1, 1, 11)) return Reading.Fail(Failure.Unsupported);
            if (!await preflightCheck(token)) return Reading.Fail(Failure.Preflight);

            var reply = await Run(path, ["-p", "/usage", "--output-format", "json",
                "--print-timeout", "25s", "--log-file", "NUL"], TimeSpan.FromSeconds(35), token);
            if (reply.TimedOut)
            {
                var partial = Classify(reply.Error + "\n" + reply.Out);
                return partial.Error == Failure.Temporary ? Reading.Fail(Failure.Temporary) : partial;
            }
            if (reply.Code != 0) return Classify(reply.Error + "\n" + reply.Out);
            try { return new(QuotaParser.ParsePrint(reply.Out, DateTimeOffset.UtcNow)); }
            catch (Exception e) when (e is JsonException or FormatException)
            {
                var failure = Classify(reply.Error + "\n" + reply.Out);
                return failure.Error == Failure.Temporary ? Reading.Fail(Failure.Unsupported) : failure;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return Reading.Fail(Failure.Temporary); }
        catch (InvalidDataException) { return Reading.Fail(Failure.Unsupported); }
        catch (System.ComponentModel.Win32Exception) { return Reading.Fail(Failure.Temporary); }
        catch (IOException) { return Reading.Fail(Failure.Temporary); }
    }

    public static async Task<bool> ProbeConnectivityAsync(CancellationToken token)
    {
        if (await ProbeEndpointAsync(HttpMethod.Head, OAuthProbeUri, token)) return true;
        return await ProbeEndpointAsync(HttpMethod.Get, Generate204Uri, token);
    }

    private static async Task<bool> ProbeEndpointAsync(HttpMethod method, Uri uri, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            using var request = new HttpRequestMessage(method, uri);
            using var response = await ProbeClient.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            var status = (int)response.StatusCode;
            return status < 500 && response.StatusCode != HttpStatusCode.ProxyAuthenticationRequired;
        }
        catch (HttpRequestException) { return false; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
    }

    private static HttpClient CreateProbeClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = true,
            ConnectTimeout = TimeSpan.FromSeconds(3.5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(4.5) };
    }

    internal static void ApplySystemProxy(ProcessStartInfo info)
    {
        try
        {
            var proxy = HttpClient.DefaultProxy;
            if (proxy is null || proxy.IsBypassed(OAuthProbeUri)) return;
            if (proxy.GetProxy(OAuthProbeUri) is not { } proxyUri || proxyUri == OAuthProbeUri) return;
            var endpoint = proxyUri.GetLeftPart(UriPartial.Authority);
            if (string.IsNullOrWhiteSpace(endpoint)) return;
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HTTPS_PROXY")) &&
                string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("https_proxy")))
                info.Environment["HTTPS_PROXY"] = endpoint;
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HTTP_PROXY")) &&
                string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("http_proxy")))
                info.Environment["HTTP_PROXY"] = endpoint;
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or UriFormatException or ArgumentException) { }
    }

    public static Reading Classify(string output)
    {
        var text = output.ToLowerInvariant();
        if (RateError().IsMatch(text))
        {
            var retry = RetryHeader().Match(output);
            TimeSpan? delay = null;
            if (retry.Success)
            {
                var value = retry.Groups[1].Value.Trim();
                if (int.TryParse(value, out var seconds) && seconds >= 0) delay = TimeSpan.FromSeconds(seconds);
                else if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
                    delay = at > DateTimeOffset.UtcNow ? at - DateTimeOffset.UtcNow : TimeSpan.Zero;
            }
            return Reading.Fail(Failure.RateLimited, delay);
        }
        if (text.Contains("no such host") || text.Contains("dial tcp") || text.Contains("network is unreachable") ||
            text.Contains("connection refused") || text.Contains("i/o timeout") || text.Contains("lookup ") ||
            text.Contains("proxyconnect") || text.Contains("tls handshake timeout"))
            return Reading.Fail(Failure.Offline);
        if (text.Contains("403 forbidden") || text.Contains("permission_denied"))
            return Reading.Fail(Failure.Denied);
        var confirmed = text.Contains("invalid_grant") || text.Contains("expired or revoked");
        if (confirmed || text.Contains("sign-in required") || text.Contains("please sign in") ||
            text.Contains("not logged in") || text.Contains("authorization url") || text.Contains("login required") ||
            text.Contains("authentication required") || text.Contains("https://accounts.google.com/") ||
            text.Contains("401 unauthorized") || AuthorizationPrompt().IsMatch(text))
            return Reading.Fail(Failure.Login, loginConfirmed: confirmed);
        return Reading.Fail(Failure.Temporary);
    }

    public static async Task<string> ReadLimited(TextReader reader, int max, CancellationToken token)
    {
        var buffer = new char[4096];
        var result = new StringBuilder();
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token)) > 0)
        {
            if (result.Length + count > max) throw new InvalidDataException("Quota report exceeds size limit.");
            result.Append(buffer, 0, count);
        }
        return result.ToString();
    }

    private static async Task<(int Code, string Out, string Error, bool TimedOut)> Run(
        string path, string[] args, TimeSpan time, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(time);
        var info = new ProcessStartInfo(path)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetTempPath()
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        info.Environment["AGY_CLI_NONINTERACTIVE_HEADLESS"] = "1";
        info.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";
        ApplySystemProxy(info);
        using var process = Process.Start(info) ?? throw new IOException("Unable to start Antigravity CLI.");
        process.StandardInput.Close();
        var outBuffer = new StringBuilder();
        var errBuffer = new StringBuilder();
        var output = PumpBoundedAsync(process.StandardOutput, outBuffer, 524288, deadline.Token);
        var error = PumpBoundedAsync(process.StandardError, errBuffer, 65536, deadline.Token);
        try
        {
            var code = await WaitForExit();
            return (code, outBuffer.ToString(), errBuffer.ToString(), false);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return (-1, outBuffer.ToString(), errBuffer.ToString(), true);
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            deadline.Cancel();
            try { await Task.WhenAll(output, error); }
            catch (Exception e) when (e is OperationCanceledException or InvalidDataException or IOException) { }
        }

        async Task<int> WaitForExit()
        {
            var exit = process.WaitForExitAsync(deadline.Token);
            var pending = new List<Task> { exit, output, error };
            while (pending.Count > 0)
            {
                var finished = await Task.WhenAny(pending);
                pending.Remove(finished);
                await finished;
            }
            return process.ExitCode;
        }
    }

    private static async Task PumpBoundedAsync(TextReader reader, StringBuilder target, int max, CancellationToken token)
    {
        var buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token)) > 0)
        {
            if (target.Length + count > max) throw new InvalidDataException("Quota report exceeds size limit.");
            target.Append(buffer, 0, count);
        }
    }

    [GeneratedRegex(@"\b429\b|resource_exhausted|too many requests|rate.limit exceeded")]
    private static partial Regex RateError();
    [GeneratedRegex(@"\b(?:paste|enter)\s+(?:(?:the|your)\s+)?(?:authorization|verification)\s+code\b")]
    private static partial Regex AuthorizationPrompt();
    [GeneratedRegex(@"(?im)\bretry-after[=:]\s*([^\r\n]+)")]
    private static partial Regex RetryHeader();
}

public sealed record AgyLoginStartResult(AgyLoginSession? Session, Uri? AuthUri, bool AlreadyLoggedIn = false, string? Error = null);
public sealed record AgyLoginSubmitResult(bool Success, string? Error = null);

public sealed partial class AgyLoginSession : IDisposable
{
    private readonly Process process;
    private readonly StringBuilder transcript = new();
    private readonly Lock sync = new();
    private readonly Task stdoutReader;
    private readonly Task stderrReader;
    private bool submitted;
    private bool disposed;

    public Uri AuthUri { get; }
    public bool IsActive => !disposed && !submitted && !process.HasExited;

    private AgyLoginSession(Process process, Uri authUri, Task stdoutReader, Task stderrReader, string initialOutput)
    {
        this.process = process;
        AuthUri = authUri;
        this.stdoutReader = stdoutReader;
        this.stderrReader = stderrReader;
        transcript.Append(initialOutput);
    }

    public static async Task<AgyLoginStartResult> StartAsync(string path, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
            return new(null, null, Error: "找不到官方 agy.exe，请先在设置中选择正确路径。");

        Process? process = null;
        try
        {
            var info = new ProcessStartInfo(path)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetTempPath()
            };
            info.ArgumentList.Add("acp");
            info.ArgumentList.Add("--login");
            info.ArgumentList.Add("--log-file");
            info.ArgumentList.Add("NUL");
            info.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";
            // Do NOT set SSH_CONNECTION here: on Windows, SSH_CONNECTION forces agy's composite_token_storage
            // out of Windows Credential Manager into file-based storage. Without SSH_CONNECTION, agy uses the
            // native Windows keyring AND automatically opens the browser to the generated OAuth URL once.
            AgySource.ApplySystemProxy(info);

            process = Process.Start(info) ?? throw new IOException("Unable to start agy acp --login.");
            var buffer = new StringBuilder();
            var bufLock = new Lock();
            var foundUrl = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);

            Task PumpAsync(StreamReader reader) => Task.Run(async () =>
            {
                var chars = new char[1024];
                try
                {
                    int read;
                    while ((read = await reader.ReadAsync(chars, 0, chars.Length)) > 0)
                    {
                        string snapshot;
                        lock (bufLock)
                        {
                            if (buffer.Length < 65536)
                                buffer.Append(chars, 0, Math.Min(read, 65536 - buffer.Length));
                            snapshot = buffer.ToString();
                        }
                        if (!foundUrl.Task.IsCompleted && ExtractAuthUri(snapshot) is { } uri)
                            foundUrl.TrySetResult(uri);
                    }
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
            }, CancellationToken.None);

            var outTask = PumpAsync(process.StandardOutput);
            var errTask = PumpAsync(process.StandardError);

            using var startupDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            startupDeadline.CancelAfter(TimeSpan.FromSeconds(15));
            var exitTask = process.WaitForExitAsync(startupDeadline.Token);

            var completed = await Task.WhenAny(foundUrl.Task, exitTask);
            if (completed == foundUrl.Task)
            {
                var uri = await foundUrl.Task;
                string initial;
                lock (bufLock) initial = buffer.ToString();
                var session = new AgyLoginSession(process, uri, outTask, errTask, initial);
                // Keep capturing subsequent output into session transcript for SubmitCodeAsync diagnostics.
                _ = Task.WhenAll(outTask, errTask).ContinueWith(_ =>
                {
                    string all;
                    lock (bufLock) all = buffer.ToString();
                    lock (session.sync)
                    {
                        session.transcript.Clear();
                        session.transcript.Append(all);
                    }
                }, TaskScheduler.Default);
                process = null;
                return new(session, uri);
            }

            await exitTask;
            await Task.WhenAll(outTask, errTask);
            string finalOutput;
            lock (bufLock) finalOutput = buffer.ToString();
            if (process.ExitCode == 0 &&
                (finalOutput.Contains("Already authenticated", StringComparison.OrdinalIgnoreCase) ||
                 finalOutput.Contains("Logged in", StringComparison.OrdinalIgnoreCase)))
            {
                process.Dispose();
                process = null;
                return new(null, null, AlreadyLoggedIn: true);
            }

            var errMsg = FormatLoginError(finalOutput, "无法启动官方 CLI 登录流程，请确认 agy 版本支持 acp --login。");
            process.Dispose();
            process = null;
            return new(null, null, Error: errMsg);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            KillQuietly(process);
            return new(null, null, Error: "等待 CLI 生成登录链接超时，请检查网络或代理后重试。");
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            KillQuietly(process);
            return new(null, null, Error: "无法启动 agy.exe 登录进程，请检查设置中的 CLI 路径。");
        }
    }

    public async Task<AgyLoginSubmitResult> SubmitCodeAsync(string rawCode, CancellationToken token)
    {
        if (disposed) return new(false, "登录会话已关闭，请重新点击「重新登录」。");
        var code = CleanCode(rawCode);
        if (string.IsNullOrEmpty(code)) return new(false, "请先粘贴浏览器显示的验证代码。");
        if (submitted || process.HasExited)
            return new(false, "当前登录会话已结束，请重新点击「重新登录」获取新的验证代码。");

        submitted = true;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await process.StandardInput.WriteLineAsync(code.AsMemory(), deadline.Token);
            await process.StandardInput.FlushAsync(deadline.Token);
            process.StandardInput.Close();

            await process.WaitForExitAsync(deadline.Token);
            await Task.WhenAll(stdoutReader, stderrReader).WaitAsync(deadline.Token);

            if (process.ExitCode == 0) return new(true);

            string output;
            lock (sync) output = transcript.ToString();
            return new(false, FormatLoginError(output, "验证代码无效或会话已过期，请点击「重新登录」获取新代码。"));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            KillQuietly(process);
            return new(false, "验证代码提交超时，请确认外网或代理通畅后点击「重新登录」重试。");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            KillQuietly(process);
            return new(false, "向 CLI 提交验证代码失败，请点击「重新登录」重试。");
        }
        finally
        {
            Dispose();
        }
    }

    public static string CleanCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        return raw.Trim().Replace("\r", "").Replace("\n", "");
    }

    public static Uri? ExtractAuthUri(string text)
    {
        var match = AuthUrlPattern().Match(text);
        if (!match.Success) return null;
        var candidate = match.Value.TrimEnd('.', ',', ')', ']', '>', '"', '\'');
        return Uri.TryCreate(candidate, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri : null;
    }

    private static string FormatLoginError(string output, string fallback)
    {
        var lower = output.ToLowerInvariant();
        if (lower.Contains("no such host") || lower.Contains("dial tcp") || lower.Contains("i/o timeout") ||
            lower.Contains("proxy") || lower.Contains("network") || lower.Contains("tls handshake"))
            return "交换登录令牌时网络或代理不可达，请确认代理正常后重新登录。";
        if (lower.Contains("invalid_grant") || lower.Contains("invalid state") ||
            lower.Contains("authorization code") || lower.Contains("couldn't log in"))
            return "验证代码无效或已过期，请重新点击「重新登录」并使用最新页面的代码。";
        return fallback;
    }

    private static void KillQuietly(Process? proc)
    {
        if (proc is null) return;
        try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        proc.Dispose();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        KillQuietly(process);
    }

    [GeneratedRegex(@"https://[^\s""'<>]+")]
    private static partial Regex AuthUrlPattern();
}
