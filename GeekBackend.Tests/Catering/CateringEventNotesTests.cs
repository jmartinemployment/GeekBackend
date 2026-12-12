using GeekApplication.Models.Catering;

namespace GeekBackend.Tests.Catering;

/// <summary>Sprint 2.5: notes by destination, and the internal note on no paper.</summary>
public class CateringEventNotesTests
{
    private static readonly CateringEventNotes Notes = new(
        "Please set up by the stage", "Loading dock on 5th", "Owner's cousin, comp the dessert",
        [new CateringDietaryNeed(2, "nut-free", "tree_nuts")]);

    [Theory]
    [InlineData(CateringDocumentKinds.Proposal)]
    [InlineData(CateringDocumentKinds.Invoice)]
    [InlineData(CateringDocumentKinds.BeoKitchen)]
    [InlineData(CateringDocumentKinds.BeoFoh)]
    [InlineData(CateringDocumentKinds.BeoDriver)]
    [InlineData(CateringDocumentKinds.Label)]
    public void An_internal_note_never_appears_on_any_paper(string kind) =>
        Assert.DoesNotContain(CateringEventNotes.ForPaper(kind, "Kitchen note", Notes), note => note.Contains("cousin", StringComparison.Ordinal));

    [Fact]
    public void Each_note_prints_where_it_belongs()
    {
        Assert.Equal(["Note: Please set up by the stage", "Dietary: 2 guests: nut-free"],
            CateringEventNotes.ForPaper(CateringDocumentKinds.Proposal, "Kitchen note", Notes));
        Assert.Equal(["Kitchen: Kitchen note", "Dietary: 2 guests: nut-free"],
            CateringEventNotes.ForPaper(CateringDocumentKinds.BeoKitchen, "Kitchen note", Notes));
        Assert.Equal(["Driver and setup: Loading dock on 5th"],
            CateringEventNotes.ForPaper(CateringDocumentKinds.BeoDriver, "Kitchen note", Notes));
        Assert.Equal(["Dietary: 2 guests: nut-free"],
            CateringEventNotes.ForPaper(CateringDocumentKinds.BeoFoh, "Kitchen note", Notes));
    }

    [Fact]
    public void Check_trims_drops_empty_needs_and_refuses_unknown_allergens()
    {
        Assert.Null(CateringEventNotes.Check(new CateringEventNotes("  hi ", "", null, [new(1, "  ", null), new(3, "vegan ", null)]), out var clean));
        Assert.Equal("hi", clean.Client);
        Assert.Null(clean.Driver);
        Assert.Equal([new CateringDietaryNeed(3, "vegan", null)], clean.DietaryNeeds);
        Assert.NotNull(CateringEventNotes.Check(new CateringEventNotes(null, null, null, [new(1, "x", "plutonium")]), out _));
        Assert.NotNull(CateringEventNotes.Check(new CateringEventNotes(null, null, null, [new(0, "x", null)]), out _));
    }

    [Fact]
    public void Needs_round_trip_through_json()
    {
        var json = CateringEventNotes.NeedsJson(Notes.DietaryNeeds);
        Assert.Equal(Notes.DietaryNeeds, CateringEventNotes.NeedsOf(json));
        Assert.Empty(CateringEventNotes.NeedsOf("not json"));
    }
}
