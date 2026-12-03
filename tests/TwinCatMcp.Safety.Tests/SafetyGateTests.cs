using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TwinCatMcp.Safety;
using Xunit;

namespace TwinCatMcp.Safety.Tests;

public sealed class SafetyGateTests : IDisposable
{
    private readonly string _logPath;

    public SafetyGateTests()
    {
        _logPath = Path.Combine(Path.GetTempPath(), $"twincat-mcp-audit-{Guid.NewGuid():N}.jsonl");
    }

    public void Dispose()
    {
        if (File.Exists(_logPath))
            File.Delete(_logPath);
    }

    private SafetyGate CreateGate(Action<SafetyOptions>? configure = null)
    {
        var options = new SafetyOptions();
        configure?.Invoke(options);
        var audit = new OperationAuditLog(_logPath, NullLogger<OperationAuditLog>.Instance);
        return new SafetyGate(Options.Create(options), audit);
    }

    [Fact]
    public void Blocked_netids_are_normalized_and_split()
    {
        var gate = CreateGate(o => o.BlockedNetIds = ["5.1.2.3.1.1, 010.0.0.7.1.1", " 192.168.1.10.1.1 "]);

        Assert.Equal(["5.1.2.3.1.1", "10.0.0.7.1.1", "192.168.1.10.1.1"], gate.BlockedNetIds);
        Assert.True(gate.IsBlocked("10.0.0.7.1.1"));
        Assert.False(gate.IsBlocked("127.0.0.1.1.1"));
        Assert.False(gate.IsBlocked(null));
    }

    [Fact]
    public void Invalid_blocked_netid_fails_closed_at_startup()
    {
        Assert.Throws<ArgumentException>(() => CreateGate(o => o.BlockedNetIds = ["production-plc"]));
    }

    [Fact]
    public void Target_access_denied_and_audited_for_blocked_netid()
    {
        var gate = CreateGate(o => o.BlockedNetIds = ["5.1.2.3.1.1"]);

        var denied = gate.CheckTargetAccess("5.1.2.3.1.1", "ConnectAds");
        var allowed = gate.CheckTargetAccess("5.1.2.3.1.2", "ConnectAds");

        Assert.Equal(SafetyVerdict.Denied, denied.Verdict);
        Assert.Equal(SafetyVerdict.Allowed, allowed.Verdict);
        var lines = File.ReadAllLines(_logPath);
        Assert.Single(lines);
        Assert.Contains("ConnectAds", lines[0]);
    }

    [Fact]
    public void Symbol_write_denied_by_default()
    {
        var gate = CreateGate();

        var decision = gate.CheckSymbolWrite("MAIN.cmd_start");

        Assert.Equal(SafetyVerdict.Denied, decision.Verdict);
        Assert.Contains("AllowAdsWrites", decision.Reason);
    }

    [Fact]
    public void Symbol_write_allowed_when_allow_ads_writes_enabled()
    {
        var gate = CreateGate(o => o.AllowAdsWrites = true);

        var decision = gate.CheckSymbolWrite("MAIN.cmd_start");

        Assert.Equal(SafetyVerdict.Allowed, decision.Verdict);
    }

    [Fact]
    public void State_transition_denied_by_default()
    {
        var gate = CreateGate();

        var decision = gate.CheckStateTransition("Run", "Stop");

        Assert.Equal(SafetyVerdict.Denied, decision.Verdict);
        Assert.Contains("AllowRuntimeStateChanges", decision.Reason);
    }

    [Fact]
    public void State_transition_allowed_when_runtime_state_changes_enabled()
    {
        var gate = CreateGate(o => o.AllowRuntimeStateChanges = true);

        var decision = gate.CheckStateTransition("Run", "Config");

        Assert.Equal(SafetyVerdict.Allowed, decision.Verdict);
    }

    [Fact]
    public void Activate_configuration_denied_by_default()
    {
        var gate = CreateGate();

        var decision = gate.CheckAutomationOperation("ActivateConfiguration");

        Assert.Equal(SafetyVerdict.Denied, decision.Verdict);
        Assert.Contains("AllowDownloads", decision.Reason);
    }

    [Fact]
    public void Activate_configuration_allowed_when_downloads_enabled()
    {
        var gate = CreateGate(o => o.AllowDownloads = true);

        var decision = gate.CheckAutomationOperation("ActivateConfiguration");

        Assert.Equal(SafetyVerdict.Allowed, decision.Verdict);
    }

    [Fact]
    public void Restart_twincat_denied_unless_runtime_state_changes_enabled()
    {
        var gate = CreateGate(o => o.AllowAdsWrites = true); // another toggle being on must not help

        var denied = gate.CheckAutomationOperation("RestartTwinCat");
        Assert.Equal(SafetyVerdict.Denied, denied.Verdict);

        var allowed = CreateGate(o => o.AllowRuntimeStateChanges = true).CheckAutomationOperation("RestartTwinCat");
        Assert.Equal(SafetyVerdict.Allowed, allowed.Verdict);
    }

    [Fact]
    public void Toggles_are_independent()
    {
        var gate = CreateGate(o => o.AllowAdsWrites = true);

        var write = gate.CheckSymbolWrite("MAIN.nCounter");
        var download = gate.CheckAutomationOperation("ActivateConfiguration");
        var stateChange = gate.CheckStateTransition("Run", "Stop");

        Assert.Equal(SafetyVerdict.Allowed, write.Verdict);
        Assert.Equal(SafetyVerdict.Denied, download.Verdict);
        Assert.Equal(SafetyVerdict.Denied, stateChange.Verdict);
    }

    [Fact]
    public void Source_edit_is_never_gated()
    {
        var gate = CreateGate();

        var decision = gate.CheckSourceEdit("POUs/MAIN.TcPOU");

        Assert.Equal(SafetyVerdict.Allowed, decision.Verdict);
    }

    [Fact]
    public void Ungated_automation_operations_are_never_gated()
    {
        var gate = CreateGate();

        Assert.Equal(SafetyVerdict.Allowed, gate.CheckAutomationOperation("Build").Verdict);
        Assert.Equal(SafetyVerdict.Allowed, gate.CheckAutomationOperation("SaveProject").Verdict);
        Assert.Equal(SafetyVerdict.Allowed, gate.CheckAutomationOperation("DeletePlcObject").Verdict);
        Assert.Equal(SafetyVerdict.Allowed, gate.CheckAutomationOperation("WritePlcObjectDeclaration").Verdict);
    }

    [Fact]
    public void Boot_project_generation_requires_download_permission()
    {
        Assert.Equal(SafetyVerdict.Denied, CreateGate(o => o.AllowAdsWrites = true).CheckAutomationOperation("SetPlcBootProject").Verdict);
        Assert.Equal(SafetyVerdict.Denied, CreateGate(o => o.AllowRuntimeStateChanges = true).CheckAutomationOperation("SetPlcBootProject").Verdict);
        Assert.Equal(SafetyVerdict.Allowed, CreateGate(o => o.AllowDownloads = true).CheckAutomationOperation("SetPlcBootProject").Verdict);
    }

    [Fact]
    public void Every_check_is_recorded_to_the_audit_log()
    {
        var gate = CreateGate(o => o.AllowAdsWrites = true);

        gate.CheckSymbolWrite("MAIN.cmd_start");
        gate.CheckStateTransition("Run", "Stop");
        gate.CheckAutomationOperation("ActivateConfiguration");
        gate.CheckSourceEdit("POUs/MAIN.TcPOU");

        var lines = File.ReadAllLines(_logPath);
        Assert.Equal(4, lines.Length);
        Assert.Contains("WriteSymbol", lines[0]);
        Assert.Contains("Allowed", lines[0]);
        Assert.Contains("SetPlcState", lines[1]);
        Assert.Contains("Automation", lines[2]);
        Assert.Contains("Denied", lines[2]); // activation denied by default
        Assert.Contains("EditSource", lines[3]);
    }

    [Fact]
    public void Hmi_preview_refused_for_blocked_or_unknown_ads_target()
    {
        var gate = CreateGate(o => o.BlockedNetIds = ["5.1.2.3.1.1"]);

        Assert.Equal(SafetyVerdict.Denied, gate.CheckHmiPreview(["127.0.0.1.1.1", "5.1.2.3.1.1"], false, "Desktop.view").Verdict);
        Assert.Equal(SafetyVerdict.Denied, gate.CheckHmiPreview([null], false, "Desktop.view").Verdict);
        Assert.Equal(SafetyVerdict.Allowed, gate.CheckHmiPreview(["5.1.2.3.1.2"], false, "Desktop.view").Verdict);
        Assert.Equal(2, File.ReadAllLines(_logPath).Length); // the guarded preview that passed is not audited
    }

    [Fact]
    public void Hmi_preview_writes_need_allow_ads_writes()
    {
        var gate = CreateGate();
        Assert.Equal(SafetyVerdict.Allowed, gate.CheckHmiPreview([null], false, "Desktop.view").Verdict); // no block list
        Assert.Equal(SafetyVerdict.Denied, gate.CheckHmiPreview([], true, "Desktop.view").Verdict);
        gate.SetToggles(allowAdsWrites: true, null, null);
        Assert.Equal(SafetyVerdict.Allowed, gate.CheckHmiPreview([], true, "Desktop.view").Verdict);
        Assert.Contains("HmiPreview", File.ReadAllText(_logPath));
    }

    [Fact]
    public void Hmi_server_changes_are_refused_for_blocked_or_unknown_runtimes_and_only_denials_are_audited()
    {
        var gate = CreateGate(o => o.BlockedNetIds = ["5.1.2.3.1.1"]);
        var blocked = gate.CheckHmiServerTargets(["127.0.0.1.1.1", "005.1.2.3.1.1"], "HmiMapSymbol", "HMI: PLC1.MAIN.bStart");
        Assert.Equal(SafetyVerdict.Denied, blocked.Verdict);
        Assert.Contains("5.1.2.3.1.1", blocked.Reason);
        Assert.Equal(SafetyVerdict.Denied, gate.CheckHmiServerTargets([null], "HmiMapSymbol", "HMI: PLC1.MAIN.bStart").Verdict);
        Assert.Equal(SafetyVerdict.Allowed, gate.CheckHmiServerTargets(["5.1.2.3.1.2"], "HmiMapSymbol", "HMI: PLC1.MAIN.bStart").Verdict);
        var lines = File.ReadAllLines(_logPath);
        Assert.Equal(2, lines.Length);
        Assert.All(lines, l => Assert.Contains("HmiMapSymbol", l));

        // Without a block list an unknown Net ID is fine (nothing to compare it with).
        var open = CreateGate();
        Assert.Equal(SafetyVerdict.Allowed, open.CheckHmiServerTargets([null, "x"], "HmiMapSymbol", "HMI").Verdict);
    }

    [Fact]
    public void The_outcome_of_an_operation_is_audited_with_its_details()
    {
        var gate = CreateGate();
        gate.RecordOutcome("WritePlcObjectImplementation", "TIPC^Plc1^Plc1 Project^POUs^MAIN", "{\"Verification\":\"verified\"}");

        var lines = File.ReadAllLines(_logPath);
        Assert.Single(lines);
        Assert.Contains("WritePlcObjectImplementation", lines[0]);
        Assert.Contains("POUs^MAIN", lines[0]);
        Assert.Contains("verified", lines[0]);
    }
}
