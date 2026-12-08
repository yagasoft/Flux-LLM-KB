using System.Text.Json;
using System.Text.RegularExpressions;

namespace FluxKnowledge.Infrastructure.SqlServer.Persistence;

internal static class RecoverySourceLifecycleMetadata
{
    internal const string Plan = "source-lifecycle-plan.json";
    internal const string State = "source-lifecycle-release.json";
    internal const string Proof = "source-lifecycle-held-proof.json";
    internal const string Checkpoints = "source-lifecycle-checkpoints.json";
    private const string Predecessor = "20261122215123_ScheduleRecursiveOutlookCapture";
    private const string Successor = "20261202004300_AddCheckpointExecutionLineage";
    private static readonly string[] Migrations = ["20261201234054_ScheduleSourceNamespaceGapReconciliation",
        "20261202002042_IndexSuppressedPhysicalSourceCandidates", Successor];
    internal static bool IsMetadata(string name) => name is Plan or State or Proof or Checkpoints;

    internal static bool ValidPlan(JsonElement plan)
    {
        if (!Keys(plan, "Version", "Commit", "Iis", "DatabaseIdentity", "Predecessor", "Target", "Migrations", "UpSha256",
            "SchemaContractSha256", "Before", "Candidate", "PayloadAcls", "Config", "Companion", "Helper", "Operator"))
            return false;
        var iis = plan.GetProperty("Iis");
        var config = plan.GetProperty("Config");
        var companion = plan.GetProperty("Companion");
        var helper = plan.GetProperty("Helper");
        var journalOperator = plan.GetProperty("Operator");
        var migrations = plan.GetProperty("Migrations");
        return VersionOne(plan) &&
            Match(Text(plan, "Commit"), "^[a-f0-9]{40}$") && Text(plan, "DatabaseIdentity") is { Length: > 0 and <= 512 } &&
            Text(plan, "Predecessor") == Predecessor && Text(plan, "Target") == Successor &&
            migrations.ValueKind == JsonValueKind.Array && migrations.EnumerateArray()
                .Select(value => value.ValueKind == JsonValueKind.String ? value.GetString() : null).SequenceEqual(Migrations) &&
            Hash(plan, "UpSha256") && Hash(plan, "SchemaContractSha256") &&
            Hashes(plan.GetProperty("Before"), "Web", "OutlookHost", "Cli") &&
            Hashes(plan.GetProperty("Candidate"), "Web", "OutlookHost") &&
            Hashes(plan.GetProperty("PayloadAcls"), "Web", "OutlookHost") &&
            Keys(iis, "Identity", "Site", "App", "Binding", "StartMode", "IdleTimeout", "Preload") &&
                Text(iis, "Identity") == "LocalSystem" && Text(iis, "Site") == "FluxKnowledge" &&
                Text(iis, "App") is { } app && Path.IsPathFullyQualified(app) && Text(iis, "Binding") == "127.0.0.1:5137:" &&
                Text(iis, "StartMode") is "AlwaysRunning" or "OnDemand" && TimeSpan.TryParse(Text(iis, "IdleTimeout"), out _) &&
                Boolean(iis, "Preload") &&
            Keys(config, "Before", "After", "Acl", "ApprovedVolumes", "JournalPipe", "RepairPipe", "OperatorOrigin") &&
                Hash(config, "Before") && Hash(config, "After") && Hash(config, "Acl") && Volumes(config.GetProperty("ApprovedVolumes")) &&
                Match(Text(config, "JournalPipe"), @"^FluxKnowledge.SourceJournal.[A-Za-z0-9.-]+$") &&
                Match(Text(config, "RepairPipe"), @"^FluxKnowledge.SourceAccess.[A-Za-z0-9.-]+$") &&
                Text(config, "OperatorOrigin") is { } origin && Match(origin, "^http://localhost:[1-9][0-9]{3,4}$") &&
                Uri.TryCreate(origin, UriKind.Absolute, out _) &&
            Keys(companion, "Task", "Launcher", "Enabled", "Config") && Hash(companion, "Task") && Hash(companion, "Launcher") &&
                Boolean(companion, "Enabled") && Hash(companion, "Config") &&
            Keys(helper, "Task", "Security", "Policies") && Hash(helper, "Task") && Hash(helper, "Security") &&
                Hashes(helper.GetProperty("Policies"), "policy.json", "journal-policy.json", "root-read-plan.json") &&
            Keys(journalOperator, "Task", "Package") && Hash(journalOperator, "Task") && Package(journalOperator.GetProperty("Package"));
    }

    internal static bool ValidState(JsonElement state, string releaseId, string planSha256, string proofSha256, out bool active)
    {
        active = false;
        if (!Keys(state, "Phase", "ReleaseId", "PlanSha256", "ReleaseProofSha256")) return false;
        var phase = Text(state, "Phase");
        active = phase == "Complete";
        return phase is "Complete" or "RolledBack" && Binding(state, releaseId, planSha256) &&
            SameHash(state, "ReleaseProofSha256", proofSha256);
    }

    internal static bool ValidProof(JsonElement value, string releaseId, string planSha256, string? checkpointsSha256, bool active) =>
        Keys(value, "Version", "ReleaseId", "PlanSha256", "Kind", "CheckpointRecordSha256") && VersionOne(value) &&
        Binding(value, releaseId, planSha256) && Text(value, "Kind") == (active ? "New" : "Old") &&
        (checkpointsSha256 is { } hash ? SameHash(value, "CheckpointRecordSha256", hash) :
            !active && Text(value, "CheckpointRecordSha256") == "");

    internal static bool ValidCheckpoints(JsonElement value, string releaseId, string planSha256) =>
        Keys(value, "ReleaseId", "PlanSha256", "Sha256") && Binding(value, releaseId, planSha256) && Hash(value, "Sha256");

    private static bool Binding(JsonElement value, string releaseId, string planSha256) =>
        Text(value, "ReleaseId") == releaseId && SameHash(value, "PlanSha256", planSha256);
    private static bool SameHash(JsonElement value, string name, string actual) => Hash(value, name) &&
        string.Equals(Text(value, name), actual, StringComparison.OrdinalIgnoreCase);
    private static bool Keys(JsonElement value, params string[] keys) => value.ValueKind == JsonValueKind.Object &&
        value.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).SequenceEqual(keys.Order(StringComparer.Ordinal));
    private static bool Match(string? value, string expression) => value is not null &&
        Regex.IsMatch(value, expression, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static bool Hash(JsonElement value, string key) => Match(Text(value, key), "^[A-F0-9]{64}$");
    private static bool Hashes(JsonElement value, params string[] keys) => Keys(value, keys) && keys.All(key => Hash(value, key));
    private static string? Text(JsonElement value, string key) => value.TryGetProperty(key, out var property) &&
        property.ValueKind == JsonValueKind.String ? property.GetString() : null;
    private static bool VersionOne(JsonElement value) => value.TryGetProperty("Version", out var version) &&
        version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out var parsed) && parsed == 1;
    private static bool Boolean(JsonElement value, string key) => value.GetProperty(key).ValueKind is JsonValueKind.True or JsonValueKind.False;

    private static bool Volumes(JsonElement value)
    {
        const string prefix = @"\\?\Volume{";
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is < 1 or > 16) return false;
        var observed = new HashSet<Guid>();
        foreach (var volume in value.EnumerateArray())
        {
            if (volume.ValueKind != JsonValueKind.String || volume.GetString() is not { } path || !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                !path.EndsWith(@"}\", StringComparison.Ordinal) || !Guid.TryParseExact(path[prefix.Length..^2], "D", out var id) || !observed.Add(id))
                return false;
        }
        return true;
    }

    private static bool Package(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || !Hash(value, "binding.json") || !Hash(value, "run-source-journal-allowlist-operator.ps1"))
            return false;
        var files = value.EnumerateObject().ToArray();
        return files.Length <= 64 && files.Select(file => file.Name).Distinct(StringComparer.Ordinal).Count() == files.Length &&
            files.All(file => Match(file.Name, @"^[A-Za-z0-9][A-Za-z0-9.-]+\.(ps1|psm1|cs|sql|json)$") && Hash(value, file.Name));
    }
}
