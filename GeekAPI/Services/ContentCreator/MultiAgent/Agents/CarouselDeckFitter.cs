using GeekAPI.Services.ContentCreator;
using GeekAPI.Services.Workflow.Domain.Entities;
using GeekAPI.Services.Workflow.Services;
using Microsoft.Extensions.Options;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Agents;

/// <summary>
/// A carousel laid out by Content Creator's own deck renderer (<see cref="GccLinkedInDocumentPdfRenderer.Fit"/>), the one that makes
/// the PDF, so the judge measures what will be printed. The first slide is the cover; the rest are interior slides.
/// </summary>
public sealed class CarouselDeckFitter(IOptions<CompanyProfileOptions> company) : ICarouselFitter
{
    public IReadOnlyList<int> SlidesUnderLegibleSize(CarouselOutput carousel) =>
        GccLinkedInDocumentPdfRenderer.Fit(DeckOf(carousel), company.Value)
            .Where(fit => fit.UnderLegibleSize)
            .Select(fit => fit.Slide)
            .ToList();

    /// <summary>The carousel as the renderer reads a deck: the first slide as the lede and cover, every other slide a section.</summary>
    public static GccLinkedInDocument.SavedDeck DeckOf(CarouselOutput carousel)
    {
        if (carousel.Slides.Count == 0) throw new ArgumentException("A carousel has slides.", nameof(carousel));
        static Section SlideSection(CarouselSlide slide) =>
            new("h2", slide.Heading, [new TextParagraph([new Run(slide.Body)])], null, []);

        var plans = new List<GccDeckSlidePlan> { new(GccDeckSlideKind.Cover) };
        plans.AddRange(carousel.Slides.Skip(1).Select(_ => new GccDeckSlidePlan(GccDeckSlideKind.Approach)));
        return new GccLinkedInDocument.SavedDeck(
            carousel.Title,
            new ContentDocument(SlideSection(carousel.Slides[0]), carousel.Slides.Skip(1).Select(SlideSection).ToList()),
            plans,
            Post: "",
            FirstComment: "");
    }
}
