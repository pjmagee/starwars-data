using Microsoft.Extensions.AI;
using StarWarsData.Frontend.Services;

namespace StarWarsData.Tests.Unit.Frontend;

[TestClass]
[TestCategory(TestTiers.Unit)]
public class ReasoningSummaryAccumulatorTests
{
    static ChatResponseUpdate Reasoning(string text, string messageId) => new(ChatRole.Assistant, [new TextReasoningContent(text)]) { MessageId = messageId };

    [TestMethod]
    public void Deltas_SameItem_Concatenate()
    {
        var acc = new ReasoningSummaryAccumulator();
        Assert.IsTrue(acc.Append(Reasoning("**Planning** I will ", "r1")));
        Assert.IsTrue(acc.Append(Reasoning("search first.", "r1")));
        Assert.AreEqual("**Planning** I will search first.", acc.Text);
    }

    [TestMethod]
    public void NewItem_StartsNewParagraph()
    {
        var acc = new ReasoningSummaryAccumulator();
        acc.Append(Reasoning("First.", "r1"));
        acc.Append(Reasoning("Second.", "r2"));
        Assert.AreEqual("First.\n\nSecond.", acc.Text);
    }

    [TestMethod]
    public void NewSummaryPart_SameItem_StartsNewParagraph()
    {
        // Shape observed live: one AGUI reasoning message carrying several whole summary parts.
        var acc = new ReasoningSummaryAccumulator();
        acc.Append(Reasoning("**Tracing lineage**\n\nI will search first.", "r1"));
        acc.Append(Reasoning("**Verifying details**", "r1"));
        Assert.AreEqual("**Tracing lineage**\n\nI will search first.\n\n**Verifying details**", acc.Text);
    }

    [TestMethod]
    public void ClosingBoldMarker_NotSplit()
    {
        var acc = new ReasoningSummaryAccumulator();
        acc.Append(Reasoning("**Tracing", "r1"));
        acc.Append(Reasoning("** lineage", "r1"));
        Assert.AreEqual("**Tracing** lineage", acc.Text);
    }

    [TestMethod]
    public void AnswerTextAndEmptyReasoning_Ignored()
    {
        var acc = new ReasoningSummaryAccumulator();
        Assert.IsFalse(acc.Append(new ChatResponseUpdate(ChatRole.Assistant, "the answer")));
        Assert.IsFalse(acc.Append(Reasoning("", "r1")));
        Assert.IsFalse(acc.HasText);
    }

    [TestMethod]
    public void Reset_Clears()
    {
        var acc = new ReasoningSummaryAccumulator();
        acc.Append(Reasoning("x", "r1"));
        acc.Reset();
        Assert.AreEqual("", acc.Text);
        acc.Append(Reasoning("y", "r2"));
        Assert.AreEqual("y", acc.Text);
    }
}
