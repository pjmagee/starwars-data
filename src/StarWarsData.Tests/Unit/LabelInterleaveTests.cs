using StarWarsData.Services;

namespace StarWarsData.Tests.Unit;

[TestClass]
[TestCategory(TestTiers.Unit)]
public class LabelInterleaveTests
{
    [TestMethod]
    public void RoundRobin_InterleavesLabelsKeepingEachLabelsOrder()
    {
        string[] items = ["h1", "h2", "h3", "q1", "q2", "b1"];
        var result = LabelInterleave.RoundRobin(items, s => s[..1]);
        CollectionAssert.AreEqual(new[] { "h1", "q1", "b1", "h2", "q2", "h3" }, result);
    }

    [TestMethod]
    public void RoundRobin_BudgetPrefix_GivesEveryLabelAShare()
    {
        // Coruscant: 103 homeworld_of + 97 hosts_headquarters returned before 110 hosted_battle.
        var items = Enumerable
            .Range(0, 103)
            .Select(i => ("homeworld_of", i))
            .Concat(Enumerable.Range(0, 97).Select(i => ("hosts_headquarters", i)))
            .Concat(Enumerable.Range(0, 110).Select(i => ("hosted_battle", i)))
            .ToList();

        var firstTwoHundred = LabelInterleave.RoundRobin(items, x => x.Item1).Take(200).ToList();

        Assert.IsTrue(firstTwoHundred.Count(x => x.Item1 == "hosted_battle") >= 66);
        Assert.AreEqual(items.Count, LabelInterleave.RoundRobin(items, x => x.Item1).Count, "nothing dropped");
    }

    [TestMethod]
    public void RoundRobin_SingleLabel_PreservesOrder()
    {
        int[] items = [3, 1, 2];
        CollectionAssert.AreEqual(items, LabelInterleave.RoundRobin(items, _ => "x"));
    }
}
