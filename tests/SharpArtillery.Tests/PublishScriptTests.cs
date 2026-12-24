using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;

namespace SharpArtillery.Tests;

/// <summary>
/// Runs the repo's publish.ps1 in a child pwsh against a throwaway repo copy, a fake user profile and a stub
/// dotnet that only logs its arguments, so the key rules are checked without packing or pushing anything.
/// </summary>
public sealed class PublishScriptTests : IDisposable
{
    private const string EnvKey = "dummy-key-from-env";
    private const string FileKey = "dummy-key-from-file";
    private const string DotEnvKey = "dummy-key-from-dotenv";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private readonly ITestOutputHelper _output;
    private readonly string _root;
    private readonly string _repo;
    private readonly string _profile;
    private readonly string _stubBin;
    private readonly string _log;
    private readonly string? _pwsh;

    public PublishScriptTests(ITestOutputHelper output)
    {
        _output = output;
        _root = Path.Combine(Path.GetTempPath(), "sharptillery-publish-" + Guid.NewGuid().ToString("N"));
        _repo = Path.Combine(_root, "repo");
        _profile = Path.Combine(_root, "profile");
        _stubBin = Path.Combine(_root, "bin");
        _log = Path.Combine(_root, "dotnet.log");
        _pwsh = OperatingSystem.IsWindows() ? FindOnPath("pwsh.exe") : null;
        if (_pwsh is null) return;

        var source = FindRepoRoot();
        Directory.CreateDirectory(Path.Combine(_repo, "src", "SharpArtillery"));
        Directory.CreateDirectory(_profile);
        Directory.CreateDirectory(_stubBin);
        File.Copy(Path.Combine(source, "publish.ps1"), Path.Combine(_repo, "publish.ps1"));
        File.Copy(Path.Combine(source, "src", "SharpArtillery", "SharpArtillery.csproj"),
            Path.Combine(_repo, "src", "SharpArtillery", "SharpArtillery.csproj"));
        // A decoy in the repo folder: the script must never pick this key up.
        File.WriteAllText(Path.Combine(_repo, ".env"), $"NUGET_API_KEY={DotEnvKey}\n");
        // Found on PATH before the real dotnet; logs its arguments and fails a push when asked to.
        File.WriteAllText(Path.Combine(_stubBin, "dotnet.cmd"),
            "@echo off\r\n" +
            "echo %*>>\"%STUB_LOG%\"\r\n" +
            "if \"%1\"==\"nuget\" exit /b %STUB_PUSH_EXIT%\r\n" +
            "exit /b 0\r\n");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task EnvironmentVariableWinsOverKeyFile()
    {
        if (!CanRun()) return;
        WriteKeyFile(FileKey + "\r\n");

        var run = await RunAsync(envKey: EnvKey);

        Assert.Equal(0, run.ExitCode);
        Assert.Contains($"--api-key {EnvKey} ", PushLine());
        AssertNoKeyPrinted(run);
    }

    [Fact]
    public async Task KeyFileUnderProfileIsTrimmed()
    {
        if (!CanRun()) return;
        WriteKeyFile("  " + FileKey + "\r\n\r\n");

        var run = await RunAsync(envKey: null);

        Assert.Equal(0, run.ExitCode);
        Assert.Contains($"--api-key {FileKey} ", PushLine());
        AssertNoKeyPrinted(run);
    }

    [Fact]
    public async Task NoKeyFailsBeforeDotnetAndNeverReadsRepoDotEnv()
    {
        if (!CanRun()) return;

        var run = await RunAsync(envKey: null);

        Assert.Equal(1, run.ExitCode);
        Assert.Empty(DotnetCalls());
        Assert.Contains("NUGET_API_KEY", run.Text);
        Assert.Contains(@".config\sharptillery\nuget.key", run.Text.Replace("\r", "").Replace("\n", ""));
        AssertNoKeyPrinted(run);
    }

    [Fact]
    public async Task RepoDotEnvKeyNeverReachesThePush()
    {
        if (!CanRun()) return;
        WriteKeyFile(FileKey);

        var run = await RunAsync(envKey: null);

        Assert.Equal(0, run.ExitCode);
        Assert.DoesNotContain(DotnetCalls(), line => line.Contains(DotEnvKey, StringComparison.Ordinal));
        AssertNoKeyPrinted(run);
    }

    [Fact]
    public async Task FailedPushExitsNonZero()
    {
        if (!CanRun()) return;

        var run = await RunAsync(envKey: EnvKey, pushExit: 7);

        Assert.Equal(7, run.ExitCode);
        Assert.Single(DotnetCalls(), line => line.StartsWith("nuget push", StringComparison.Ordinal));
        AssertNoKeyPrinted(run);
    }

    private sealed record Run(int ExitCode, string Text);

    private bool CanRun()
    {
        if (_pwsh is not null) return true;
        // publish.ps1 is Windows-only (backslash paths, publish.cmd); there is nothing to check elsewhere.
        _output.WriteLine("Skipped: needs Windows with pwsh on PATH.");
        return false;
    }

    private void WriteKeyFile(string text)
    {
        var dir = Path.Combine(_profile, ".config", "sharptillery");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "nuget.key"), text);
    }

    private async Task<Run> RunAsync(string? envKey, int pushExit = 0)
    {
        var start = new ProcessStartInfo(_pwsh!)
        {
            WorkingDirectory = _repo,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", "publish.ps1" })
            start.ArgumentList.Add(arg);
        start.Environment["USERPROFILE"] = _profile;
        start.Environment["HOME"] = _profile;
        start.Environment["PATH"] = _stubBin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        start.Environment["STUB_LOG"] = _log;
        start.Environment["STUB_PUSH_EXIT"] = pushExit.ToString(System.Globalization.CultureInfo.InvariantCulture);
        // Never let a key from the machine running the tests into the child.
        start.Environment.Remove("NUGET_API_KEY");
        if (envKey is not null) start.Environment["NUGET_API_KEY"] = envKey;

        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(Patience);
        }
        catch (TimeoutException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        return new Run(process.ExitCode, await stdout + await stderr);
    }

    private List<string> DotnetCalls() =>
        File.Exists(_log) ? File.ReadAllLines(_log).Where(l => l.Length > 0).ToList() : new List<string>();

    private string PushLine() => Assert.Single(DotnetCalls(), l => l.StartsWith("nuget push", StringComparison.Ordinal));

    private static void AssertNoKeyPrinted(Run run)
    {
        Assert.DoesNotContain("dummy-key", run.Text, StringComparison.Ordinal);
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "publish.ps1"))) return dir.FullName;
        }
        throw new InvalidOperationException("publish.ps1 not found above " + AppContext.BaseDirectory);
    }

    private static string? FindOnPath(string file) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir.Trim(), file))
            .FirstOrDefault(File.Exists);
}
