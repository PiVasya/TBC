using System.Diagnostics;
using System.Xml.Linq;
using tbc.Services;
using tbc.Services.CodeGen;

// Unlike the deployment tests, compile the actual generated Telegram application.
// This smoke never connects to Telegram, Docker or the constructor's PostgreSQL.
DirectoryInfo? root = new DirectoryInfo(Directory.GetCurrentDirectory());
while (root is not null && !File.Exists(Path.Combine(root.FullName, "TBC_2.0_plan.txt"))) root = root.Parent;
if (root is null) throw new InvalidOperationException("Run this smoke inside the TBC repository.");
await LiveChecks.RunAsync();
var templates = Path.Combine(root.FullName, "tbc", "Templates");
var temp = Directory.CreateTempSubdirectory("tbc-runtime-smoke-").FullName;
try
{
    const string schema = """
        {"nodes":[
          {"id":"1","type":"StartNode","data":{"command":"/start"}},
          {"id":"2","type":"TextNode","data":{"label":"Hello","saveToDb":false,"notifyAdmin":true}},
          {"id":"3","type":"DelayNode","data":{"duration":"0"}},
          {"id":"4","type":"ActionNode","data":{"label":"Choose","saveToDb":false}},
          {"id":"5","type":"ButtonNode","data":{"label":"Next"}},
          {"id":"6","type":"QuestionNode","data":{"label":"Question?","saveToDb":false,"delete":true}}
        ],"edges":[{"source":"1","target":"2"},{"source":"2","target":"3"},
          {"source":"3","target":"4"},{"source":"4","target":"5"},{"source":"5","target":"6"}]}
        """;
    var (code, proj, docker) = SchemaCodeGenerator.GenerateCode(schema,
        "123456789:ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghi", 456, 1, templates, 42);
    if (code.Contains("UseNpgsql") || proj.Contains("Npgsql") || !docker.Contains("COPY Storage/"))
        throw new InvalidOperationException("Generated bot is not using the independent SQLite project.");
    await File.WriteAllTextAsync(Path.Combine(temp, "Program.cs"), code);
    await File.WriteAllTextAsync(Path.Combine(temp, "Dockerfile"), docker);
    var project = XDocument.Parse(proj);
    project.Root!.Element("PropertyGroup")!.Add(new XElement("StartupObject", "GeneratedBot.StorageChecks"));
    project.Save(Path.Combine(temp, "BotCode.csproj"));
    DockerBotBuilder.CopyStorageSource(templates, temp);
    DockerBotBuilder.CopyWebSource(templates, temp);
    File.Copy(Path.Combine(root.FullName, "tests", "BotRuntimeSmoke", "StorageChecks.cs.txt"),
        Path.Combine(temp, "StorageChecks.cs"));

    var psi = new ProcessStartInfo("dotnet") { WorkingDirectory = temp, UseShellExecute = false };
    foreach (var arg in new[] { "run", "--project", "BotCode.csproj", "--", temp }) psi.ArgumentList.Add(arg);
    using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Could not start generated bot smoke.");
    await proc.WaitForExitAsync();
    if (proc.ExitCode != 0) throw new InvalidOperationException($"Generated bot smoke failed ({proc.ExitCode}).");
    Console.WriteLine("Actual generated bot and SQLite runtime smoke checks passed.");
}
finally { Directory.Delete(temp, recursive: true); }
