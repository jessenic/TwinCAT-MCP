using System.Text.Json;
using TwinCatMcp.Hmi.Markup;

namespace TwinCatMcp.Hmi.Tests.Markup;

public class HmiTriggersTests
{
    private static HmiTriggerList Load() => HmiTriggers.Parse(MarkupFixtures.Read("Triggers.json"));

    [Fact]
    public void EventsAreSplitIntoSourceAndName()
    {
        var events = Load().Events;
        Assert.Equal(3, events.Count);

        Assert.True(events[0].IsOwnerEvent);
        Assert.Equal("onPressed", events[0].EventName);
        Assert.Equal("%ctx%owner::Id|EventRegistrationMode=Resolve%/ctx%", events[0].Source);

        Assert.Null(events[1].EventName); // a symbol-change event: the dots are inside the binding
        Assert.Equal("%s%PLC1.MAIN.bAlarm%/s%", events[1].Source);
        Assert.Equal("Alarm changed", events[1].DisplayName);
        Assert.False(events[1].IsOwnerEvent);

        Assert.Equal("OtherButton", events[2].Source);
        Assert.Equal("onPressed", events[2].EventName);
    }

    [Fact]
    public void ActionsAreTypedWithNestedBranches()
    {
        var actions = Load().Events[0].Actions;
        Assert.Equal(["Comment", "WriteToSymbol", "Condition"], actions.Select(a => a.ObjectType));
        Assert.Equal("Start the line and report back", actions[0].Comment);

        var write = actions[1];
        Assert.Equal("%s%PLC1.MAIN.bStart%/s%", write.SymbolExpression);
        Assert.Equal("StaticValue", write.Value!.ObjectType);
        Assert.Equal(JsonValueKind.True, write.Value.Value!.Value.ValueKind);
        var success = Assert.Single(write.Branches);
        Assert.Equal("success", success.Kind);
        Assert.Equal("%i%LastAction%/i%", Assert.Single(success.Actions).SymbolExpression);

        var condition = actions[2];
        Assert.Equal(["if", "elseif", "else"], condition.Branches.Select(b => b.Kind));
        var first = condition.Branches[0];
        Assert.Equal(2, first.Conditions.Count);
        Assert.Equal("%s%PLC1.MAIN.bAuto%/s%", first.Conditions[0].Compare1!.SymbolExpression);
        Assert.Equal("==", first.Conditions[0].Operator);
        Assert.Equal("AND", first.Conditions[0].Logic);
        Assert.Equal("!%pp%Locked%/pp%", first.Conditions[1].Compare1!.FunctionExpression);
        Assert.Equal("%s%PLC1.MAIN.sStatus%/s%", Assert.Single(first.Actions).Value!.SymbolExpression);

        var function = Assert.Single(condition.Branches[1].Actions);
        Assert.Equal("TcHmi.Functions.Beckhoff.SetLocale", function.FunctionName);
        Assert.Equal("de", Assert.Single(function.Parameters).Value!.Value.GetString());

        var @switch = Assert.Single(condition.Branches[2].Actions);
        Assert.Equal("SwitchCase", @switch.ObjectType);
        Assert.Equal("%i%SelectedSlot%/i%", @switch.Compare!.SymbolExpression);
        Assert.Equal(["case", "default"], @switch.Branches.Select(b => b.Kind));
        Assert.Equal(1, @switch.Branches[0].CaseValue!.Value!.Value.GetInt32());
        var script = Assert.Single(@switch.Branches[1].Actions);
        Assert.Equal("JavaScript", script.ObjectType);
        Assert.False(script.Active);
        Assert.Contains("console.log", script.Source);
    }

    [Fact]
    public void TheOlderConditionShapeHasTrueAndFalseBranches()
    {
        var condition = Assert.Single(Load().Events[1].Actions);
        Assert.Equal(["true", "false"], condition.Branches.Select(b => b.Kind));
        Assert.Equal("%s%PLC1.MAIN.bAlarm%/s%", Assert.Single(condition.Branches[0].Conditions).Compare1!.SymbolExpression);
        var api = Assert.Single(condition.Branches[0].Actions);
        Assert.Equal(("NavMenu", "closeMenu"), (api.Control, api.FunctionName));
        var template = Assert.Single(condition.Branches[1].Actions);
        Assert.Equal("Open view", template.TemplateName);
        Assert.Equal("Main.view", Assert.Single(template.Parameters).Value!.Value.GetString());
    }

    [Fact]
    public void ReferencedSymbolsAndFunctionsAreFlattened()
    {
        var triggers = Load();
        Assert.Equal(
        [
            "%s%PLC1.MAIN.bStart%/s%", "%i%LastAction%/i%", "%s%PLC1.MAIN.bAuto%/s%", "%pp%Locked%/pp%",
            "%ctrl%StatusText::Text%/ctrl%", "%s%PLC1.MAIN.sStatus%/s%", "%s%PLC1.MAIN.nMode%/s%", "%i%SelectedSlot%/i%",
            "%ctrl%SlotPopup%/ctrl%", "%s%PLC1.MAIN.nSlot%/s%", "%s%PLC1.MAIN.bAlarm%/s%", "%pp%Value%/pp%", "%i%Step%/i%",
        ], triggers.SymbolExpressions);
        Assert.Equal(["TcHmi.Functions.Beckhoff.SetLocale", "Project.Functions.OpenSlot"], triggers.FunctionNames);
        Assert.Equal(13, HmiTriggers.Flatten(triggers.Events.SelectMany(e => e.Actions)).Count());
    }

    [Fact]
    public void EmptyAndOddInputsParse()
    {
        Assert.Empty(HmiTriggers.Parse("[]").Events);
        var single = Assert.Single(HmiTriggers.Parse("{ \"event\": \"A.onPressed\", \"actions\": [ { \"objectType\": \"Future\", \"x\": 1 } ] }").Events);
        var action = Assert.Single(single.Actions);
        Assert.Equal("Future", action.ObjectType);
        Assert.True(action.Active);
        Assert.Equal(1, action.Json.GetProperty("x").GetInt32());
        Assert.ThrowsAny<JsonException>(() => HmiTriggers.Parse("[ { \"event\": "));
    }

    [Theory]
    [InlineData("")]
    [InlineData("\r\n  \r\n")]
    public void AnEmptyScriptBlockIsNoTriggers(string json)
    {
        var triggers = HmiTriggers.Parse(json);
        Assert.Empty(triggers.Events);
        Assert.Empty(triggers.SymbolExpressions);
    }

    [Fact]
    public void SymbolsAnEventListensToAreReferenced()
    {
        // Real user controls react to a parameter or PLC symbol with no action mentioning it again.
        var triggers = HmiTriggers.Parse("""
            [
              { "event": "%pp%Pressed%/pp%", "actions": [ { "objectType": "WriteToSymbol", "symbolExpression": "%i%X%/i%",
                "value": { "objectType": "StaticValue", "value": 1 } } ] },
              { "event": "%ctx%owner::Id|EventRegistrationMode=Resolve%/ctx%.onPressed", "actions": [] },
              { "event": "%s%PLC1.MAIN.bAlarm%/s%", "actions": [] }
            ]
            """);
        Assert.Equal(["%pp%Pressed%/pp%", "%i%X%/i%", "%s%PLC1.MAIN.bAlarm%/s%"], triggers.SymbolExpressions);
    }

    [Fact]
    public void ANonStringObjectTypeDoesNotThrow()
    {
        var action = Assert.Single(Assert.Single(HmiTriggers.Parse(
            "[ { \"event\": \"A.onPressed\", \"actions\": [ { \"objectType\": \"Future\", \"list\": [ { \"objectType\": 5 } ] } ] } ]").Events).Actions);
        Assert.Equal("Future", action.ObjectType);
        Assert.Empty(action.Branches);
    }
}
