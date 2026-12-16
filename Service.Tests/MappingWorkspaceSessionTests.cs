using Mulse.Ui.Models;

namespace Service.Tests;

public sealed class MappingWorkspaceSessionTests
{
    [Fact]
    public void OwnerIdentity_IsDraftScopedAndUsesTheFullParentPath()
    {
        var session = new MappingWorkspaceSession();
        session.BeginDraft("orders");
        var firstMap = new Dictionary<string, string>();
        var secondMap = new Dictionary<string, string>();
        var firstNode = session.GetOwner(session.Root, new object(), "node");
        var secondNode = session.GetOwner(session.Root, new object(), "node");
        var first = session.GetOwner(firstNode, firstMap, "parsed-data-map", "{}");
        var second = session.GetOwner(secondNode, secondMap, "parsed-data-map", "{}");

        Assert.NotEqual(first.Identity, second.Identity);
        Assert.StartsWith(firstNode.Identity.Path + "/", first.Identity.Path, StringComparison.Ordinal);
        Assert.StartsWith(secondNode.Identity.Path + "/", second.Identity.Path, StringComparison.Ordinal);
        Assert.Equal(first, session.GetOwner(firstNode, firstMap, "parsed-data-map", "{}"));

        var priorDraft = first.Identity;
        session.BeginDraft("orders");
        Assert.Throws<InvalidOperationException>(() => session.Get(priorDraft));
    }

    [Fact]
    public void Revision_AdvancesForSourceChangesAndExplicitChangeAndRevert()
    {
        var session = new MappingWorkspaceSession();
        session.BeginDraft("orders");
        var owner = session.GetOwner(session.Root, new object(), "xslt", "original");
        session.SetCapabilities(owner.Identity, [new("Analyze", MappingCapabilityStatus.Editable, "")]);
        var ticket = session.BeginOperation(owner.Identity, "Analyze", "original");

        owner = session.ObserveSource(owner.Identity, "changed");
        Assert.Equal(1, owner.Revision);
        Assert.False(session.IsCurrent(ticket, "changed"));
        owner = session.ObserveSource(owner.Identity, "original");
        Assert.Equal(2, owner.Revision);
        Assert.False(session.IsCurrent(ticket, "original"));

        var afterChange = session.BeginOperation(owner.Identity, "Analyze", "original");
        owner = session.RecordMutation(owner.Identity, "original");
        Assert.Equal(3, owner.Revision);
        Assert.False(session.IsCurrent(afterChange, "original"));
    }

    [Fact]
    public void CapabilityGate_RejectsSourceOnlyAndUnavailableOperationsWithReasons()
    {
        var session = new MappingWorkspaceSession();
        session.BeginDraft("orders");
        var owner = session.GetOwner(session.Root, new object(), "xslt", "<source />");
        session.SetCapabilities(owner.Identity,
        [
            new("Apply", MappingCapabilityStatus.Editable, ""),
            new("StructureEdit", MappingCapabilityStatus.SourceOnly, "Structural XSLT edits are not proven."),
            new("Preview", MappingCapabilityStatus.Unavailable, "No safe preview backend is available.")
        ]);

        Assert.Equal(MappingCapabilityStatus.Editable, session.GetCapability(owner.Identity, "Apply").Status);
        Assert.Equal(MappingCapabilityStatus.Unavailable, session.GetCapability(owner.Identity, "Unknown").Status);
        Assert.Throws<InvalidOperationException>(() => session.BeginOperation(owner.Identity, "StructureEdit", "<source />"));
        Assert.Throws<InvalidOperationException>(() => session.BeginOperation(owner.Identity, "Preview", "<source />"));
        Assert.Throws<ArgumentException>(() => session.SetCapabilities(owner.Identity,
            [new("Edit", MappingCapabilityStatus.SourceOnly, "" )]));
    }

    [Fact]
    public void DraftState_IsBoundedOwnerScopedAndInvalidatesPendingOperations()
    {
        var session = new MappingWorkspaceSession();
        session.BeginDraft("orders");
        var first = session.GetOwner(session.Root, new object(), "xml-map", "source");
        var second = session.GetOwner(session.Root, new object(), "xml-map", "source");
        session.SetCapabilities(first.Identity, [new("Preview", MappingCapabilityStatus.Editable, "")]);
        var ticket = session.BeginOperation(first.Identity, "Preview", "source");

        session.SetDraftState(first.Identity, "selected-target", "/Order/Id");
        session.RecordMutation(first.Identity, "source");

        Assert.True(session.TryGetDraftState<string>(first.Identity, "selected-target", out var selection));
        Assert.Equal("/Order/Id", selection);
        Assert.False(session.TryGetDraftState<string>(second.Identity, "selected-target", out _));
        Assert.False(session.IsCurrent(ticket, "source"));
        Assert.Throws<ArgumentException>(() => session.SetDraftState(first.Identity, "large", new string('x', MappingWorkspaceSession.MaxArtifactCharacters + 1)));
        Assert.Throws<ArgumentException>(() => session.SetDraftState(first.Identity, new string('k', 129), "invalid key"));

        session.BeginDraft("orders");
        Assert.Throws<InvalidOperationException>(() => session.TryGetDraftState<string>(first.Identity, "selected-target", out _));
    }

    [Fact]
    public void Artifacts_AreBoundedOwnerScopedAndProvenanceChecked()
    {
        var session = new MappingWorkspaceSession();
        session.BeginDraft("orders");
        var first = session.GetOwner(session.Root, new object(), "xml-map");
        var second = session.GetOwner(session.Root, new object(), "xml-map");
        var sourceSchema = new MappingArtifact("source-schema", MappingArtifactKind.Schema, MappingArtifactEnd.Source,
            MappingArtifactProvenance.InspectionSchema, "application/xml", "<schema />");
        var targetSchema = new MappingArtifact("target-schema", MappingArtifactKind.Schema, MappingArtifactEnd.Target,
            MappingArtifactProvenance.AttachedContract, "application/xml", "<schema />", IsTransient: false);
        var sample = new MappingArtifact("sample", MappingArtifactKind.Example, MappingArtifactEnd.Source,
            MappingArtifactProvenance.SampleHint, "application/xml", "<input />");
        session.ReplaceArtifacts(first.Identity, [sourceSchema, targetSchema, sample]);

        Assert.Equal(new[] { sourceSchema, targetSchema, sample }, session.GetArtifacts(first.Identity));
        Assert.Empty(session.GetArtifacts(second.Identity));
        Assert.Throws<ArgumentException>(() => session.ReplaceArtifacts(first.Identity,
            [sample, sample with { Id = "sample-duplicate" }, new MappingArtifact("bad", MappingArtifactKind.Schema,
                MappingArtifactEnd.None, MappingArtifactProvenance.SampleHint, "application/xml", "x")]));
        Assert.Throws<ArgumentException>(() => session.ReplaceArtifacts(first.Identity,
            [sample with { Text = new string('x', MappingWorkspaceSession.MaxArtifactCharacters + 1) }]));

        session.ClearArtifacts(first.Identity);
        Assert.Empty(session.GetArtifacts(first.Identity));
    }
}
