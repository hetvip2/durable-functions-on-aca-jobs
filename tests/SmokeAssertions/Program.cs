using System.Text.Json;

if (args.Length != 2)
{
    throw new ArgumentException("Usage: SmokeAssertions <status|uri|verify> <file-or-directory>");
}

if (args[0] == "status")
{
    using var document = JsonDocument.Parse(File.ReadAllText(args[1]));
    Console.WriteLine(document.RootElement.GetProperty("runtimeStatus").GetString());
    return;
}

if (args[0] == "uri")
{
    using var document = JsonDocument.Parse(File.ReadAllText(args[1]));
    Console.WriteLine(document.RootElement.GetProperty("statusQueryGetUri").GetString());
    return;
}

if (args[0] != "verify")
{
    throw new ArgumentException($"Unknown command '{args[0]}'.");
}

var directory = args[1];
using var singleStart = Read("single-start.json");
using var fanoutStart = Read("fanout-start.json");
using var failureStart = Read("failure-start.json");
using var state = Read("arm-state.json");
var singleId = singleStart.RootElement.GetProperty("id").GetString();
var fanoutId = fanoutStart.RootElement.GetProperty("id").GetString();
var failureId = failureStart.RootElement.GetProperty("id").GetString();
var executions = state.RootElement.GetProperty("executions").EnumerateArray().ToArray();
var singleExecutions = executions.Where(value => value.GetProperty("correlationId").GetString() == singleId).ToArray();
var fanoutExecutions = executions.Where(value => value.GetProperty("correlationId").GetString() == fanoutId).ToArray();
var failureExecutions = executions.Where(value => value.GetProperty("correlationId").GetString() == failureId).ToArray();

Require(singleExecutions.Length == 1, "Single scenario must create exactly one execution.");
Require(fanoutExecutions.Length == 5, "Fan-out scenario must create exactly five executions.");
Require(fanoutExecutions.Select(value => value.GetProperty("shard").GetString()).Order().SequenceEqual(["0", "1", "2", "3", "4"]), "Fan-out shards must be exactly 0 through 4.");
Require(failureExecutions.Length == 1 && failureExecutions[0].GetProperty("statusQueries").GetInt32() == 0, "Failure scenario must suppress downstream polling.");

var singleHistory = File.ReadAllText(Path.Combine(directory, "single-status.json"));
var fanoutHistory = File.ReadAllText(Path.Combine(directory, "fanout-status.json"));
var failureHistory = File.ReadAllText(Path.Combine(directory, "failure-status.json"));
Require(singleHistory.Contains("StartAcaJob") && singleHistory.Contains("GetAcaJobStatus"), "Single history is missing expected activities.");
Require(Count(fanoutHistory, "StartAcaJob") >= 5, "Fan-out history is missing five start activities.");
Require(failureHistory.Contains("StartAcaJob") && !failureHistory.Contains("GetAcaJobStatus"), "Failure history does not prove downstream suppression.");
Console.WriteLine($"PASS: single={singleId}; fanout={fanoutId}; failure={failureId}; ARM executions={executions.Length}");

JsonDocument Read(string name) => JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, name)));
static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
static int Count(string value, string marker) => (value.Length - value.Replace(marker, string.Empty, StringComparison.Ordinal).Length) / marker.Length;