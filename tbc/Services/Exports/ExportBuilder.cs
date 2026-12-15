using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;
using tbc.Services.CodeGen;

namespace tbc.Services.Exports;

internal sealed class ExportBuilder(string templates, ILogger logger)
{
    public static string ImageTag(string id) => $"tbc-export-{id}:1";
    public static string FileName(string id, string target) => $"tbc-bot-{id}" + (target switch
    {
        "linux-x64" => ".file", "win-x64" => ".exe", "rpm-x64" => ".rpm",
        "android-arm64" => ".apk", "docker-x64" => ".tar", _ => throw new ArgumentOutOfRangeException(nameof(target))
    });

    public static async Task PrepareAsync(string templates, string root, string id, ExportSpec spec)
    {
        // No real Telegram token is supplied to the generator in export mode.
        var (code, _, _) = SchemaCodeGenerator.GenerateCode(spec.Schema, "", spec.AdminId, 1, templates, 1);
        var android = spec.Target == "android-arm64";
        await File.WriteAllTextAsync(Path.Combine(root, "Program.cs"), code);
        DockerBotBuilder.CopyStorageSource(templates, root);
        DockerBotBuilder.CopyWebSource(templates, root);
        var sources = Path.Combine(templates, "Export");
        var settings = $$"""
            namespace GeneratedBot;
            internal static class ExportSettings
            {
                internal const string Id = "{{id}}";
                internal const string Name = {{JsonSerializer.Serialize(spec.Name)}};
                internal static readonly bool Container = {{(spec.Target == "docker-x64" ? "true" : "false")}};
                internal static readonly bool Installed = {{(spec.Target == "rpm-x64" ? "true" : "false")}};
            }
            """;
        await File.WriteAllTextAsync(Path.Combine(root, "ExportSettings.cs"), settings);
        File.Copy(Path.Combine(sources, "TokenValidation.cs.txt"), Path.Combine(root, "TokenValidation.cs"));
        if (android)
        {
            File.Delete(Path.Combine(root, "Web", "BotDashboard.cs"));
            Directory.Delete(Path.Combine(root, "wwwroot"), true);
            File.Copy(Path.Combine(sources, "AndroidRuntime.cs.txt"), Path.Combine(root, "AndroidRuntime.cs"));
            File.Copy(Path.Combine(sources, "AndroidManifest.xml.tpl"), Path.Combine(root, "AndroidManifest.xml"));
            var project = XDocument.Load(Path.Combine(sources, "Android.csproj.tpl"));
            project.Root!.Element("PropertyGroup")!.Add(new XElement("ApplicationId", $"by.tbc.generated.b{id}"));
            project.Save(Path.Combine(root, "BotCode.csproj"));
        }
        else
        {
            File.Copy(Path.Combine(sources, "PortableRuntime.cs.txt"), Path.Combine(root, "PortableRuntime.cs"));
            File.Copy(Path.Combine(sources, "Portable.csproj.tpl"), Path.Combine(root, "BotCode.csproj"));
        }
        var dockerfile = android ? "Dockerfile.android.tpl" : "Dockerfile.portable.tpl";
        var text = await File.ReadAllTextAsync(Path.Combine(sources, dockerfile));
        if (!android)
        {
            var suffix = spec.Target switch
            {
                "rpm-x64" => "Dockerfile.rpm.tpl", "docker-x64" => "Dockerfile.container.tpl", _ => "Dockerfile.binary.tpl"
            };
            text += "\n" + await File.ReadAllTextAsync(Path.Combine(sources, suffix));
            if (spec.Target == "rpm-x64")
                await File.WriteAllTextAsync(Path.Combine(root, "bot.spec"),
                    (await File.ReadAllTextAsync(Path.Combine(sources, "bot.spec.tpl"))).Replace("__PACKAGE__", $"tbc-bot-{id}", StringComparison.Ordinal));
        }
        // All replacements are selected from an allowlist, not shell expressions.
        text = text.Replace("__RID__", spec.Target == "win-x64" ? "win-x64" : "linux-x64", StringComparison.Ordinal)
            .Replace("__BINARY__", spec.Target == "win-x64" ? "BotCode.exe" : "BotCode", StringComparison.Ordinal)
            .Replace("__PACKAGE__", $"tbc-bot-{id}", StringComparison.Ordinal);
        await File.WriteAllTextAsync(Path.Combine(root, "Dockerfile"), text);
    }

    public async Task BuildAsync(string id, ExportSpec spec, string destination, Action<int> progress, CancellationToken ct)
    {
        var root = Directory.CreateTempSubdirectory("tbc-export-build-").FullName;
        var tag = ImageTag(id);
        string? container = null;
        string? imageId = null;
        try
        {
            await PrepareAsync(templates, root, id, spec);
            progress(3);
            var target = spec.Target switch
            {
                "rpm-x64" => "rpm-artifact", "docker-x64" => "container", "android-arm64" => "apk-artifact", _ => "binary-artifact"
            };
            progress(4);
            // Do not overwrite any tag left by another build or an external user.
            if (!string.IsNullOrWhiteSpace(await Docker(ct, "image", "ls", "--quiet", "--filter", $"reference={tag}")))
                throw new InvalidOperationException("Export image tag already exists.");
            await Docker(ct, "build", "--platform", "linux/amd64", "--target", target,
                "--label", $"tbc.export.id={id}", "-t", tag, root);
            var inspect = (await Docker(ct, "image", "inspect", "--format", "{{.Id}} {{index .Config.Labels \"tbc.export.id\"}}", tag)).Trim().Split(' ');
            if (inspect.Length != 2 || inspect[1] != id || !IsImageId(inspect[0]))
                throw new InvalidOperationException("Built export image did not have the expected identity.");
            imageId = inspect[0];
            progress(5);
            var partial = destination + ".partial";
            try
            {
                if (spec.Target == "docker-x64")
                    await Docker(ct, "image", "save", "-o", partial, tag);
                else
                {
                    // A scratch image is only a transport for the artifact. It
                    // is never started. Copy through Docker API/CLI, not host mounts.
                    var created = (await Docker(ct, "create", "--name", $"tbc-export-artifact-{id}",
                        "--label", $"tbc.export.id={id}", imageId, "/artifact")).Trim();
                    if (created.Length != 64 || !created.All(Uri.IsHexDigit)) throw new InvalidOperationException("Invalid export container ID.");
                    container = created;
                    await Docker(ct, "cp", $"{container}:/artifact", partial);
                }
                VerifyFile(partial, spec.Target);
                File.Move(partial, destination);
            }
            finally { if (File.Exists(partial)) File.Delete(partial); }
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            if (container is not null) await Cleanup(cleanup.Token, "rm", container);
            if (imageId is not null)
            {
                try
                {
                    // Only remove the unique tag if it still identifies our image.
                    var current = (await Docker(cleanup.Token, "image", "inspect", "--format", "{{.Id}}", tag)).Trim();
                    if (current == imageId) await Cleanup(cleanup.Token, "image", "rm", tag);
                }
                catch (Exception ex) { logger.LogWarning("Export image cleanup failed ({Type}).", ex.GetType().Name); }
            }
            try { Directory.Delete(root, true); }
            catch (Exception ex) { logger.LogWarning("Export build context cleanup failed ({Type}).", ex.GetType().Name); }
        }
    }

    private static bool IsImageId(string value) => value.StartsWith("sha256:", StringComparison.Ordinal) && value.Length == 71 && value.AsSpan(7).ToArray().All(Uri.IsHexDigit);

    internal static void VerifyFile(string path, string target)
    {
        using var file = File.OpenRead(path);
        if (file.Length < 512 || file.Length > 1024L * 1024 * 1024) throw new InvalidOperationException("Unexpected export file size.");
        Span<byte> header = stackalloc byte[512];
        file.ReadExactly(header);
        bool valid = target switch
        {
            "linux-x64" => header[..4].SequenceEqual(new byte[] { 0x7f, 0x45, 0x4c, 0x46 }) && header[4] == 2 && header[18] == 0x3e && header[19] == 0,
            "win-x64" => header[..2].SequenceEqual("MZ"u8),
            "rpm-x64" => header[..4].SequenceEqual(new byte[] { 0xed, 0xab, 0xee, 0xdb }),
            "android-arm64" => header[..4].SequenceEqual(new byte[] { 0x50, 0x4b, 3, 4 }),
            "docker-x64" => header.Slice(257, 5).SequenceEqual("ustar"u8),
            _ => false
        };
        if (!valid) throw new InvalidOperationException("Unexpected export file format.");
    }

    private async Task Cleanup(CancellationToken ct, params string[] args)
    {
        try { await Docker(ct, args); }
        catch (Exception ex) { logger.LogWarning("Export Docker cleanup failed ({Type}).", ex.GetType().Name); }
    }

    private async Task<string> Docker(CancellationToken ct, params string[] args)
    {
        var psi = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start Docker.");
        // Drain output concurrently, keeping a bounded diagnostic tail.
        var stdout = ReadTail(process.StandardOutput, 16_384);
        var stderr = ReadTail(process.StandardError, 16_384);
        try { await process.WaitForExitAsync(ct); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync();
            await Task.WhenAll(stdout, stderr);
            throw;
        }
        await Task.WhenAll(stdout, stderr);
        if (process.ExitCode != 0)
        {
            logger.LogError("Docker export command {Command} failed ({ExitCode}): {Output}", args[0], process.ExitCode, (await stderr) + "\n" + (await stdout));
            throw new InvalidOperationException("Docker export command failed.");
        }
        return await stdout;
    }

    private static async Task<string> ReadTail(StreamReader reader, int limit)
    {
        var buffer = new char[4096];
        var text = new System.Text.StringBuilder();
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory())) > 0)
        {
            text.Append(buffer, 0, read);
            if (text.Length > limit) text.Remove(0, text.Length - limit);
        }
        return text.ToString();
    }
}
