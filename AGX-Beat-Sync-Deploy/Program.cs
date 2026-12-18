using System.Diagnostics;
using System.Globalization;
using Spectre.Console;

namespace AGX_Beat_Sync_Deploy;

class Program
{
    private const string GcsBucketName = "agx-beat-sync-builds";
    /// <summary>GCP project that owns the bucket (must have active billing).</summary>
    private const string GcpProjectId = "aggh-483802";

    /// <summary>Solution root (AGX-Beat-Sync), resolved from executable location so paths work when run from bin/Debug/net9.0.</summary>
    private static string SolutionRoot =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));

    private static string ProjectPath => Path.Combine(SolutionRoot, "AGX-Beat-Sync", "AGX-Beat-Sync.csproj");

    static async Task<int> Main(string[] args)
    {
        // With --url-only, stdout carries nothing but the final URL: everything else goes to stderr.
        var urlOnly = args.Contains("--url-only");
        if (urlOnly)
        {
            args = args.Where(arg => arg != "--url-only").ToArray();
            AnsiConsole.Console = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Out = new AnsiConsoleOutput(Console.Error)
            });
        }

        try
        {
            AnsiConsole.Write(new FigletText("AGX Beat Sync Deploy").Color(Color.Aqua));

            // Parse arguments
            var configuration = args.Length > 0 ? args[0] : "Release";
            var runtime = args.Length > 1 ? args[1] : "win-x64";

            AnsiConsole.MarkupLine($"[cyan]Configuration:[/] {configuration}");
            AnsiConsole.MarkupLine($"[cyan]Runtime:[/] {runtime}");
            AnsiConsole.WriteLine();

            // Step 1: Build the project (fail fast on compile errors)
            if (!await BuildProject(configuration, runtime))
            {
                AnsiConsole.MarkupLine("[red]Build failed. Fix errors before deploying.[/]");
                return 1;
            }

            // Step 2: Publish the project
            var publishPath = await PublishProject(configuration, runtime);
            if (publishPath == null)
            {
                AnsiConsole.MarkupLine("[red]Failed to publish project[/]");
                return 1;
            }

            return await DeployArchive(publishPath, runtime, urlOnly);
        }
        catch (Exception ex)
        {
            AnsiConsole.WriteException(ex);
            return 1;
        }
    }

    static async Task<bool> BuildProject(string configuration, string runtime)
    {
        return await AnsiConsole.Status()
            .Spinner(Spinner.Known.Dots)
            .StartAsync("Building AGX-Beat-Sync...", async _ =>
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = "dotnet",
                    Arguments = $"build \"{ProjectPath}\" -c {configuration} -r {runtime}",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                var process = Process.Start(startInfo);
                if (process == null)
                {
                    AnsiConsole.MarkupLine("[red]Failed to start dotnet build process.[/]");
                    return false;
                }
                var output = await process.StandardOutput.ReadToEndAsync();
                var error = await process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();
                if (process.ExitCode != 0)
                {
                    AnsiConsole.MarkupLine("[red]Build failed:[/]");
                    AnsiConsole.WriteLine(output);
                    AnsiConsole.WriteLine(error);
                    return false;
                }
                AnsiConsole.MarkupLine("[green]✓ Build succeeded[/]");
                return true;
            });
    }

    static async Task<string?> PublishProject(string configuration, string runtime)
    {
        return await AnsiConsole.Status()
            .Spinner(Spinner.Known.Dots)
            .StartAsync("Publishing AGX-Beat-Sync...", async ctx =>
            {
                var publishDir = Path.Combine(Path.GetTempPath(), $"agx-beat-sync-publish-{Guid.NewGuid()}");
                Directory.CreateDirectory(publishDir);

                var startInfo = new ProcessStartInfo
                {
                    FileName = "dotnet",
                    Arguments = $"publish \"{ProjectPath}\" -c {configuration} -r {runtime} --self-contained true -o \"{publishDir}\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                var process = Process.Start(startInfo);
                if (process == null)
                {
                    AnsiConsole.MarkupLine("[red]Failed to start dotnet publish process[/]");
                    return null;
                }

                var output = await process.StandardOutput.ReadToEndAsync();
                var error = await process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();

                if (process.ExitCode != 0)
                {
                    AnsiConsole.MarkupLine("[red]Publish failed:[/]");
                    AnsiConsole.WriteLine(output);
                    AnsiConsole.WriteLine(error);
                    return null;
                }

                ctx.Status($"Published to {publishDir}");
                AnsiConsole.MarkupLine($"[green]✓ Published successfully[/]");

                var files = Directory.GetFiles(publishDir, "*", SearchOption.AllDirectories);
                AnsiConsole.MarkupLine($"[dim]  {files.Length} files in publish directory[/]");

                return publishDir;
            });
    }

    static async Task<int> DeployArchive(string publishPath, string runtime, bool urlOnly)
    {
        var version = DateTime.UtcNow.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
        var destination = $"gs://{GcsBucketName}/{runtime}/{version}.zip";
        var stage = "Zipping";
        var timer = Stopwatch.StartNew();

        try
        {
            AnsiConsole.MarkupLine("[cyan]Zipping published output...[/]");
            var zipPath = Path.Combine(Path.GetTempPath(), $"agx-beat-sync-{runtime}-{version}.zip");
            System.IO.Compression.ZipFile.CreateFromDirectory(
                publishPath, zipPath, System.IO.Compression.CompressionLevel.Optimal, false);
            var size = $"{new FileInfo(zipPath).Length / (1024.0 * 1024.0):F1} MiB";
            AnsiConsole.MarkupLine($"[green]Zipped[/] {size} in {timer.Elapsed.TotalSeconds:F1}s");

            try { Directory.Delete(publishPath, true); } catch { /* best-effort */ }

            stage = "Uploading";
            timer.Restart();
            AnsiConsole.MarkupLine($"[cyan]Uploading[/] {size} to {Markup.Escape(destination)}");
            await AnsiConsole.Status().Spinner(Spinner.Known.Dots)
                .StartAsync("Checking GCS bucket...", async context =>
                {
                    var check = await RunGsutil($"ls gs://{GcsBucketName}");
                    if (check.ExitCode != 0)
                    {
                        context.Status("Creating GCS bucket...");
                        await RunGsutilOrThrow($"mb -p {GcpProjectId} gs://{GcsBucketName}", "Bucket setup");
                    }

                    context.Status($"Uploading {size}...");
                    await RunGsutilOrThrow($"cp \"{zipPath}\" \"{destination}\"", "Upload");
                });
            AnsiConsole.MarkupLine($"[green]Uploaded[/] {size} in {timer.Elapsed.TotalSeconds:F1}s");

            stage = "Finalizing";
            timer.Restart();
            AnsiConsole.MarkupLine("[cyan]Finalizing deployment...[/]");
            try
            {
                File.Delete(zipPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AnsiConsole.MarkupLine($"[yellow]Could not delete temporary archive {Markup.Escape(zipPath)}[/]");
            }

            AnsiConsole.MarkupLine($"[green]Finalized[/] in {timer.Elapsed.TotalSeconds:F1}s");
            if (urlOnly)
            {
                Console.WriteLine($"https://storage.googleapis.com/{GcsBucketName}/{Uri.EscapeDataString(runtime)}/{version}.zip");
                return 0;
            }

            AnsiConsole.MarkupLine("[green]✓ Deployment successful![/]");
            AnsiConsole.MarkupLine($"[cyan]Version:[/] {version}");
            AnsiConsole.MarkupLine($"[cyan]GCS Path:[/] {Markup.Escape(destination)}");
            return 0;
        }
        catch (Exception ex)
        {
            var cause = stage switch
            {
                "Zipping" => "Check the publish directory, temporary directory permissions, and free disk space.",
                "Uploading" => GetUploadCause(ex),
                _ => "Check access to the temporary archive."
            };
            var details = new Markup(
                $"[bold]Stage[/] {stage} ({timer.Elapsed.TotalSeconds:F1}s)\n" +
                $"[bold]GCS object[/] {Markup.Escape(destination)}\n" +
                $"[bold]Likely cause[/] {Markup.Escape(cause)}\n" +
                $"[bold]Details[/] {Markup.Escape(ex.Message)}");
            AnsiConsole.Write(new Panel(details).Header("Deployment failed").BorderColor(Color.Red));
            return 1;
        }
    }

    static string GetUploadCause(Exception error)
    {
        var message = error.Message;
        if (error is System.ComponentModel.Win32Exception ||
            message.Contains("not recognized", StringComparison.OrdinalIgnoreCase))
            return "Check that the Google Cloud CLI and gsutil are installed and on PATH.";

        if (message.Contains("401", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("credentials", StringComparison.OrdinalIgnoreCase))
            return "Check Google Cloud credentials. Run gcloud auth login if needed.";

        if (message.Contains("403", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("AccessDenied", StringComparison.OrdinalIgnoreCase))
            return "Check the active Google Cloud account, bucket permissions, and project billing.";

        return "Check Google Cloud access, bucket availability, and network connectivity.";
    }

    static async Task RunGsutilOrThrow(string arguments, string operation)
    {
        var result = await RunGsutil(arguments);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"{operation} failed (gsutil exit code {result.ExitCode}). {result.Details}".TrimEnd());
    }

    static async Task<(int ExitCode, string Details)> RunGsutil(string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c gsutil {arguments}",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Could not start gsutil.");

        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var diagnostics = await error;
        var standardOutput = await output;

        // Keep the panel concise even when gsutil includes transfer progress in stderr.
        var details = string.IsNullOrWhiteSpace(diagnostics) ? standardOutput : diagnostics;
        var lastLines = details.Split(new[] { '\r', '\n' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .TakeLast(3);
        return (process.ExitCode, string.Join(Environment.NewLine, lastLines));
    }
}
