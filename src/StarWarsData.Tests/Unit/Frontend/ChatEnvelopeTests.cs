using StarWarsData.Frontend.Services;

namespace StarWarsData.Tests.Unit.Frontend;

[TestClass]
[TestCategory(TestTiers.Unit)]
public class ChatEnvelopeTests
{
    [TestMethod]
    public void Compose_ThinkHarderOff_EmitsNoEffortTag()
    {
        var wire = ChatEnvelope.Compose("[CONTINUITY: Canon] [PREFER: auto]", "Who is Yoda?", thinkHarder: false);
        Assert.AreEqual("[CONTINUITY: Canon] [PREFER: auto] Who is Yoda?", wire);
        Assert.IsFalse(wire.Contains("EFFORT", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public void Compose_ThinkHarderOn_AppendsEffortAfterExistingTags()
    {
        var wire = ChatEnvelope.Compose("[CONTINUITY: Legends] [PREFER: chart]", "Who is Yoda?", thinkHarder: true);
        Assert.AreEqual("[CONTINUITY: Legends] [PREFER: chart] [EFFORT: high] Who is Yoda?", wire);
    }

    [TestMethod]
    public void Compose_SidebarEnvelopeWithSelection_KeepsOrder()
    {
        var wire = ChatEnvelope.Compose("[CONTINUITY: Both] [PAGE: galaxy-map][SUBJECT: Tatooine] [SELECTION: \"a \\] b\"]", "Tell me more", thinkHarder: true);
        Assert.AreEqual("[CONTINUITY: Both] [PAGE: galaxy-map][SUBJECT: Tatooine] [SELECTION: \"a \\] b\"] [EFFORT: high] Tell me more", wire);
    }

    [TestMethod]
    public void Compose_EmptyPrefix_StillWorks()
    {
        Assert.AreEqual("hi", ChatEnvelope.Compose("", "hi", false));
        Assert.AreEqual("[EFFORT: high] hi", ChatEnvelope.Compose("", "hi", true));
    }

    [TestMethod]
    public void Strip_RemovesAllLeadingTagsIncludingEffort()
    {
        var wire = ChatEnvelope.Compose("[CONTINUITY: Canon] [PREFER: auto]", "Who is Yoda?", thinkHarder: true);
        Assert.AreEqual("Who is Yoda?", ChatEnvelope.Strip(wire));
    }

    [TestMethod]
    public void Strip_HandlesSidebarEnvelopeWithEscapedSelection()
    {
        // Mirrors CopilotSidebar.EscapeForEnvelope output for the selection `x ] [y] "z"`.
        var wire = "[CONTINUITY: Both] [PAGE: galaxy-map][SUBJECT: Tatooine][FACETS: year=0] [SELECTION: \"x \\] [y\\] \\\"z\\\"\"] [EFFORT: high] Tell me more";
        Assert.AreEqual("Tell me more", ChatEnvelope.Strip(wire));
    }

    [TestMethod]
    public void Strip_LeavesPlainTextAndInlineBracketsAlone()
    {
        Assert.AreEqual("Who is Yoda?", ChatEnvelope.Strip("Who is Yoda?"));
        Assert.AreEqual("What does [EFFORT: high] mean?", ChatEnvelope.Strip("What does [EFFORT: high] mean?"));
        Assert.AreEqual("[Note] Who is Yoda?", ChatEnvelope.Strip("[Note] Who is Yoda?"));
        Assert.AreEqual("", ChatEnvelope.Strip(null));
    }

    [TestMethod]
    public void ThinkHarder_Availability_DerivedFromAuthUntilServerFlagExists()
    {
        Assert.IsFalse(ThinkHarder.IsAvailable(isAuthenticated: false));
        Assert.IsTrue(ThinkHarder.IsAvailable(isAuthenticated: true));
        Assert.IsFalse(ThinkHarder.IsAvailable(isAuthenticated: true, serverAvailable: false));
        Assert.IsTrue(ThinkHarder.IsAvailable(isAuthenticated: false, serverAvailable: true));
        Assert.AreEqual(ThinkHarder.UnavailableTooltip, ThinkHarder.Tooltip(available: false, enabled: true));
    }
}
