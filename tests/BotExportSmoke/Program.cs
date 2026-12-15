using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using tbc.Services;
using tbc.Services.Exports;

DirectoryInfo? root = new(Directory.GetCurrentDirectory());
while (root is not null && !File.Exists(Path.Combine(root.FullName, "TBC_2.0_plan.txt"))) root = root.Parent;
if (root is null) throw new InvalidOperationException("Run this smoke inside TBC.");
var templates = Path.Combine(root.FullName, "tbc", "Templates");
var temp = Directory.CreateTempSubdirectory("tbc-export-smoke-").FullName;
const string graph = """
    {"nodes":[{"id":"1","type":"StartNode","data":{"command":"/start"}},
              {"id":"2","type":"TextNode","data":{"label":"Hello","saveToDb":true}}],
     "edges":[{"source":"1","target":"2"}]}
    """;
const string fakeToken = "123456789:NOT_A_REAL_SECRET_FOR_EXPORT_TEST";
using var doc = JsonDocument.Parse(graph);
using var withToken = JsonDocument.Parse($$"""
    {"name":"Demo","target":"linux-x64","adminId":"","telegramToken":"{{fakeToken}}","schema":{{graph}}}
    """);
var request = withToken.RootElement.Deserialize<ExportRequest>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
var spec = ExportSpec.Parse(request);
if (spec.Schema.Contains(fakeToken) || spec.AdminId != 0) throw new Exception("Unexpected export credentials/settings.");
void Reject(ExportRequest invalid)
{
    try { ExportSpec.Parse(invalid); }
    catch (InvalidBuildRequestException) { return; }
    throw new Exception("Invalid export request was accepted.");
}
Reject(request with { Target = "../../bad" });
Reject(request with { AdminId = "no" });
using var bad = JsonDocument.Parse(graph.Replace("\"id\":\"2\"", "\"id\":\"2;bad\""));
Reject(request with { Schema = bad.RootElement });
using var factory = LoggerFactory.Create(log => log.AddConsole());
var exporter = new ExportBuilder(templates, factory.CreateLogger("ExportSmoke"));
try
{
    foreach (var target in ExportSpec.Targets)
    {
        var id = Guid.NewGuid().ToString("N");
        var path = Path.Combine(temp, target);
        Directory.CreateDirectory(path);
        var configuration = ExportSpec.Parse(request with { Target = target });
        await ExportBuilder.PrepareAsync(templates, path, id, configuration);
        var code = await File.ReadAllTextAsync(Path.Combine(path, "Program.cs"));
        var docker = await File.ReadAllTextAsync(Path.Combine(path, "Dockerfile"));
        if (code.Contains(fakeToken) || !code.Contains("const string token = \"\";") || docker.Contains("__RID__") || docker.Contains("__BINARY__"))
            throw new Exception($"Invalid generated source for {target}.");
        if (target == "android-arm64")
        {
            if (File.Exists(Path.Combine(path, "Web", "BotDashboard.cs")) || !docker.Contains("apk-artifact")) throw new Exception("Invalid Android project.");
        }
        else if (!File.Exists(Path.Combine(path, "PortableRuntime.cs"))) throw new Exception("Portable runtime missing.");
        Console.WriteLine($"PASS: {target} token-free source and build recipe");
        if (target == "linux-x64")
        {
            var project = XDocument.Load(Path.Combine(path, "BotCode.csproj"));
            project.Root!.Element("PropertyGroup")!.Add(new XElement("StartupObject", "GeneratedBot.PortableChecks"));
            project.Save(Path.Combine(path, "BotCode.csproj"));
            File.Copy(Path.Combine(root.FullName, "tests", "BotExportSmoke", "PortableChecks.cs.txt"), Path.Combine(path, "PortableChecks.cs"));
            var command = new ProcessStartInfo("dotnet") { WorkingDirectory = path, UseShellExecute = false };
            foreach (var arg in new[] { "run", "--project", "BotCode.csproj", "--", path }) command.ArgumentList.Add(arg);
            using var process = Process.Start(command) ?? throw new Exception("Could not compile portable runtime.");
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) throw new Exception("Portable runtime checks failed.");
        }
        var realBuild = target == "android-arm64" ? args.Contains("--android") : args.Contains("--docker");
        if (!realBuild) continue;
        var output = Path.Combine(temp, ExportBuilder.FileName(id, target));
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(45));
        await exporter.BuildAsync(id, configuration, output, step => Console.WriteLine($"{target}: milestone {step}"), deadline.Token);
        ExportBuilder.VerifyFile(output, target);
        Console.WriteLine($"PASS: actual {target} artifact ({new FileInfo(output).Length:N0} bytes)");
        File.Delete(output);
    }
    Console.WriteLine("Portable export recipes and runtime smoke checks passed.");
}
finally { Directory.Delete(temp, true); }
