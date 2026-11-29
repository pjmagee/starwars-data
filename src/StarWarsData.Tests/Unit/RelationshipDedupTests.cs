using StarWarsData.Models.Entities;
using StarWarsData.Models.Queries;
using StarWarsData.Services.KnowledgeGraph;

namespace StarWarsData.Tests.Unit;

/// <summary>
/// Issue #58: a relationship stored from both ends (<c>Luke -[master_of]-&gt; Brakiss</c> from Luke's
/// infobox and <c>Brakiss -[apprentice_of]-&gt; Luke</c> from Brakiss's) must appear once on the node
/// panel, in <c>get_relationships</c>, in the label counts and in the Graph Explorer.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class RelationshipDedupTests
{
    const int Luke = 319;
    const int Brakiss = 7146;
    const int Mara = 1620;

    static EntityEdgeRowDto Row(string label, string direction, int otherId, string? phase1Qualifier = null, bool holocronOnly = false) =>
        new()
        {
            Label = label,
            Direction = direction,
            OtherId = otherId,
            OtherName = $"#{otherId}",
            Phase1Qualifier = phase1Qualifier,
            IsHolocronOnly = holocronOnly,
        };

    [TestMethod]
    public void MergeRows_ForwardEdgeAndReversedTwin_ShowOnce()
    {
        var rows = RelationshipDedup.MergeRows([(Row("master_of", "out", Brakiss), 1.0), (Row("master_of", "in", Brakiss, "Jedi Master"), 1.0), (Row("master_of", "out", Mara), 1.0)]);

        Assert.HasCount(2, rows);
        var brakiss = rows.Single(r => r.OtherId == Brakiss);
        Assert.AreEqual("out", brakiss.Direction, "On a tie the entity's own infobox edge wins.");
        Assert.AreEqual("Jedi Master", brakiss.Phase1Qualifier, "Metadata only the twin carries is kept.");
    }

    [TestMethod]
    public void MergeRows_HigherWeightWins()
    {
        var rows = RelationshipDedup.MergeRows([(Row("master_of", "out", Brakiss, "out-row"), 0.5), (Row("master_of", "in", Brakiss, "in-row"), 0.9)]);

        Assert.HasCount(1, rows);
        Assert.AreEqual("in", rows[0].Direction);
        Assert.AreEqual("in-row", rows[0].Phase1Qualifier);
    }

    [TestMethod]
    public void MergeRows_KeepsHolocronContextFromEitherTwin()
    {
        var older = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var newer = older.AddDays(5);
        var annotated = new EntityEdgeRowDto
        {
            Label = "master_of",
            Direction = "in",
            OtherId = Brakiss,
            Role = "Jedi Master",
            HolocronAppliedAt = older,
            HolocronJobId = "job-old",
        };
        var filled = new EntityEdgeRowDto
        {
            Label = "MASTER_OF",
            Direction = "out",
            OtherId = Brakiss,
            Description = "Trained him at the academy",
            HolocronAppliedAt = newer,
            HolocronJobId = "job-new",
        };

        var rows = RelationshipDedup.MergeRows([(annotated, 1.0), (filled, 1.0)]);

        Assert.HasCount(1, rows, "Labels compare case-insensitively.");
        var row = rows[0];
        Assert.AreEqual("out", row.Direction);
        Assert.AreEqual("Jedi Master", row.Role);
        Assert.AreEqual("Trained him at the academy", row.Description);
        Assert.AreEqual(newer, row.HolocronAppliedAt);
        Assert.AreEqual("job-new", row.HolocronJobId, "Job id travels with the newest timestamp.");
    }

    [TestMethod]
    public void MergeRows_HolocronAddRestatingABaseEdge_IsNotHolocronOnly()
    {
        var rows = RelationshipDedup.MergeRows([(Row("master_of", "out", Brakiss, holocronOnly: true), 0.0), (Row("master_of", "in", Brakiss), 1.0)]);

        Assert.HasCount(1, rows);
        Assert.IsFalse(rows[0].IsHolocronOnly);
    }

    [TestMethod]
    public void MergeRows_DifferentLabelsToTheSameEntity_StaySeparate()
    {
        var rows = RelationshipDedup.MergeRows([(Row("master_of", "out", Brakiss), 1.0), (Row("enemy_of", "out", Brakiss), 1.0)]);

        Assert.HasCount(2, rows);
    }

    [TestMethod]
    public void DistinctFromEntity_KeepsStrongerCopy()
    {
        var own = new RelationshipEdge
        {
            FromId = Luke,
            ToId = Brakiss,
            Label = "master_of",
            Weight = 1.0,
            Evidence = "own",
        };
        var reversed = new RelationshipEdge
        {
            FromId = Luke,
            ToId = Brakiss,
            Label = "master_of",
            Weight = 1.0,
            Evidence = "reversed",
        };
        var other = new RelationshipEdge
        {
            FromId = Luke,
            ToId = Mara,
            Label = "partner_of",
            Weight = 0.7,
        };

        var edges = RelationshipDedup.DistinctFromEntity([own, other, reversed]);

        Assert.HasCount(2, edges);
        Assert.AreEqual("own", edges.Single(e => e.ToId == Brakiss).Evidence, "On a tie the first (outgoing) copy is kept.");
    }

    [TestMethod]
    public void CountLabels_CountsEachRelationshipOnce()
    {
        // Out: Luke master_of Brakiss, Luke master_of Mara. In (already reverse-mapped): Brakiss
        // apprentice_of Luke → master_of Brakiss.
        var counts = RelationshipDedup.CountLabels([(Luke, "master_of", Brakiss), (Luke, "master_of", Mara), (Luke, "master_of", Brakiss), (Brakiss, "apprentice_of", Luke)]);

        Assert.AreEqual(2, counts[Luke]["master_of"]);
        Assert.AreEqual(1, counts[Brakiss]["apprentice_of"]);
    }

    [TestMethod]
    public void Tracker_RejectsFlippedAndReverseTwinSpellings()
    {
        var tracker = new RelationshipDedup.Tracker();

        Assert.IsTrue(tracker.TryAdd(Luke, Brakiss, "master_of"), "stored");
        Assert.IsFalse(tracker.TryAdd(Luke, Brakiss, "master_of"), "same edge again");
        Assert.IsFalse(tracker.TryAdd(Brakiss, Luke, "apprentice_of"), "the reverse twin as stored");
        Assert.IsTrue(tracker.TryAdd(Luke, Mara, "master_of"), "a different relationship");
    }

    [TestMethod]
    public void Tracker_ReverseFirst_StillRejectsForward()
    {
        var tracker = new RelationshipDedup.Tracker();

        Assert.IsTrue(tracker.TryAdd(Brakiss, Luke, "apprentice_of"));
        Assert.IsFalse(tracker.TryAdd(Luke, Brakiss, "master_of"));
    }

    [TestMethod]
    public void Tracker_SymmetricLabel_MatchesEitherDirection()
    {
        var tracker = new RelationshipDedup.Tracker();

        Assert.IsTrue(tracker.TryAdd(Luke, Mara, "sibling_of"));
        Assert.IsFalse(tracker.TryAdd(Mara, Luke, "sibling_of"));
    }

    [TestMethod]
    public void Tracker_ForwardLabelsSharingAReverse_StayDistinct()
    {
        // has_event and has_important_event both reverse to happened_in; they are different facts.
        var tracker = new RelationshipDedup.Tracker();

        Assert.IsTrue(tracker.TryAdd(1, 2, "has_event"));
        Assert.IsTrue(tracker.TryAdd(1, 2, "has_important_event"));
        Assert.IsFalse(tracker.TryAdd(2, 1, "happened_in"), "the flipped view of either is a repeat");
    }
}
