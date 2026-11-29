using StarWarsData.Services.AI.Agents.Holocron;
using StarWarsData.Services.KnowledgeGraph.NodeBuilders;
using StarWarsData.Tests.Infrastructure;

namespace StarWarsData.Tests.Unit;

/// <summary>
/// The Holocron prompt offers, and its pre-flight accepts, only the labels in
/// <see cref="HolocronPreflight.ExpectedTargetsByLabel"/>. Every label the Phase 5 relabels write
/// (issues #67, #74, #75, #76) must be in it, with a declared target range, or the model is never
/// shown the specific label and falls back to the generic <c>affiliated_with</c>.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class HolocronLabelVocabularyTests
{
    static IEnumerable<object[]> RelabelOutputs() =>
        new[]
        {
            AffiliationRelabel.AffiliatedWith,
            AffiliationRelabel.UsedBy,
            AffiliationRelabel.OwnedBy,
            AffiliationRelabel.InvolvedInEvent,
            AffiliationRelabel.ServedAt,
            AffiliationRelabel.BasedAt,
            VesselTargetRelabel.HomeVessel,
            YearEventRelabel.EventInvolves,
            EquipmentMakerRelabel.ComponentMadeBy,
            ConflictSideEncoder.ForcesInvolved,
        }
            .Concat(VesselTargetRelabel.Labels.Values)
            .Distinct()
            .Select(l => new object[] { l });

    [TestMethod]
    [DynamicData(nameof(RelabelOutputs))]
    public void RelabelOutput_IsInHolocronVocabulary_WithDeclaredTargets(string label)
    {
        Assert.IsTrue(HolocronPreflight.ExpectedTargetsByLabel.TryGetValue(label, out var targets), $"'{label}' is written by Phase 5 but missing from FieldSemantics.Relationships");
        Assert.IsNotEmpty(targets, $"'{label}' has no declared target types");
    }

    [TestMethod]
    public void AddEdge_RejectsTargetOutsideDeclaredRange()
    {
        var types = new Dictionary<int, string> { [2] = "Character", [3] = "Organization" };
        // owned_by accepts a Character; affiliated_with's range does not include a Structure.
        Assert.IsTrue(
            HolocronPreflight.IsAddEdgeValid(1, 1, 2, AffiliationRelabel.OwnedBy, [.. HolocronPreflight.ExpectedTargetsByLabel.Keys], [], [], types, HolocronPreflight.ExpectedTargetsByLabel)
        );
        types[3] = "Structure";
        Assert.IsFalse(
            HolocronPreflight.IsAddEdgeValid(1, 1, 3, AffiliationRelabel.AffiliatedWith, [.. HolocronPreflight.ExpectedTargetsByLabel.Keys], [], [], types, HolocronPreflight.ExpectedTargetsByLabel)
        );
    }
}
