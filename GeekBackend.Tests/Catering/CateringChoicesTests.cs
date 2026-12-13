using GeekApplication.Models.Catering;

namespace GeekBackend.Tests.Catering;

/// <summary>Sprint 5.3: choice groups on items and the picks on a line.</summary>
public class CateringChoicesTests
{
    private static readonly CateringChoiceOption Chaufa = new(Guid.NewGuid(), "Arroz chaufa");
    private static readonly CateringChoiceOption Yuca = new(Guid.NewGuid(), "Yuca frita", 150);
    private static readonly CateringChoiceOption Salad = new(Guid.NewGuid(), "Ensalada", -50);
    private static readonly CateringChoiceGroup Sides = new(Guid.NewGuid(), "Sides", 2, 2, [Chaufa, Yuca, Salad]);

    private static CateringLinePick Pick(params CateringChoiceOption[] options) => new(Sides.Id, options.Select(o => o.Id).ToList());

    [Fact]
    public void A_choose_two_group_refuses_a_guest_with_one_pick()
    {
        var error = CateringChoices.Resolve("Lomo tray", [Sides], [Pick(Chaufa)], strict: true, out _);
        Assert.Equal("Lomo tray: choose 2 for Sides.", error);
    }

    [Fact]
    public void Staff_may_save_one_of_two_and_see_one_of_two_picked()
    {
        Assert.Null(CateringChoices.Resolve("Lomo tray", [Sides], [Pick(Chaufa)], strict: false, out var choices));
        var choice = Assert.Single(choices);
        Assert.False(choice.Complete);
        Assert.Equal("1 of 2 picked", choice.Progress);
        Assert.Equal("Sides: Arroz chaufa", choice.Text);
    }

    [Fact]
    public void Picks_read_under_the_line_and_move_the_price()
    {
        Assert.Null(CateringChoices.Resolve("Lomo tray", [Sides], [Pick(Chaufa, Yuca)], strict: true, out var choices));
        Assert.Equal("Sides: Arroz chaufa, Yuca frita", Assert.Single(choices).Text);
        Assert.Equal(150, CateringChoices.PriceChange(choices));
    }

    [Fact]
    public void Nobody_picks_more_than_the_most_or_an_option_the_group_lacks()
    {
        Assert.NotNull(CateringChoices.Resolve("Lomo tray", [Sides], [Pick(Chaufa, Yuca, Salad)], strict: false, out _));
        Assert.NotNull(CateringChoices.Resolve("Lomo tray", [Sides], [new CateringLinePick(Sides.Id, [Guid.NewGuid()])], strict: false, out _));
        Assert.NotNull(CateringChoices.Resolve("Lomo tray", [Sides], [new CateringLinePick(Guid.NewGuid(), [])], strict: false, out _));
    }

    [Fact]
    public void An_unpicked_group_still_shows_on_the_line()
    {
        Assert.Null(CateringChoices.Resolve("Lomo tray", [Sides], null, strict: false, out var choices));
        Assert.Equal("Sides: still to choose", Assert.Single(choices).Text);
    }

    [Fact]
    public void Groups_that_cannot_work_are_refused_and_saved_ones_get_ids()
    {
        Assert.Null(CateringChoices.Check([Sides]));
        Assert.NotNull(CateringChoices.Check([Sides with { Min = 4, Max = 4 }]));
        Assert.NotNull(CateringChoices.Check([Sides with { Min = 2, Max = 1 }]));
        Assert.NotNull(CateringChoices.Check([Sides with { Options = [] }]));
        Assert.NotNull(CateringChoices.Check([Sides with { Options = [Chaufa, Chaufa with { Id = Guid.NewGuid() }] }]));
        var cleaned = CateringChoices.Clean([new CateringChoiceGroup(Guid.Empty, " Sides ", 1, 1, [new CateringChoiceOption(Guid.Empty, " Yuca ")])]);
        Assert.NotEqual(Guid.Empty, cleaned[0].Id);
        Assert.NotEqual(Guid.Empty, cleaned[0].Options[0].Id);
        Assert.Equal(("Sides", "Yuca"), (cleaned[0].Name, cleaned[0].Options[0].Name));
    }

    [Fact]
    public void Saved_choices_round_trip()
    {
        Assert.Null(CateringChoices.Resolve("Lomo tray", [Sides], [Pick(Chaufa, Yuca)], strict: true, out var choices));
        var back = CateringChoices.LineOf(CateringChoices.ToJson(choices));
        Assert.Equal(choices.Single().Text, back.Single().Text);
        Assert.Equal(150, CateringChoices.PriceChange(back));
    }
}
