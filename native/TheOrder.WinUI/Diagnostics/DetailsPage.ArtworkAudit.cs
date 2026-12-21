using Microsoft.UI.Xaml.Media;
using TheOrder.Domain;

namespace TheOrder.WinUI.Views;

public sealed partial class DetailsPage
{
    // The window's isolated Test controller supplies only synthetic artwork/metadata.
    // Exercise the real XAML and retry handler without opening or editing a library item.
    internal async Task<object> AuditArtworkLayoutAsync(WorkMetadata work, IImagePipeline pipeline)
    {
        if (!Program.TestFlag("VISUAL_TEST"))
            throw new InvalidOperationException("Visual Test required.");
        HeroStage.Images = pipeline;
        HeroFallbackCover.Pipeline = pipeline;
        HeroTitle.Text = work.Title;
        HeroFacts.SetWork(work, work.Title);
        HeroStatusText.Text = "当前状态 · 未设置";
        HeroRatingText.Text = "未评分";
        HeroPlayText.Text = "累计 0 小时 0 分钟 · 1 次 · 1 条历史记录";
        LastPlayedText.Text = "最近游玩 · 今天 15:33";
        HeroFallbackCover.SourceKey = new("synthetic-scene");
        HeroStage.SetPolicy(false, false, MaterialMode.Standard);
        heroPresentation.SetPending(false);
        var choice = new BannerChoice(new("synthetic-scene"), "", 1, "fixture", work.Id) { Width = 1600, Height = 900 };
        SetHeroArtwork(choice);
        await Settle();
        var effectsOff = Snapshot();
        SetHeroArtwork(choice with { Key = new("synthetic-retry") });
        await Settle();
        var missing = Snapshot();
        OnRetryHeroArtwork(this, new RoutedEventArgs());
        await Settle();
        var retry = Snapshot();
        SetHeroArtwork(null);
        await Settle();
        var noBanner = Snapshot();
        HeroFallbackCover.SourceKey = new("synthetic-poster-retry");
        await Settle();
        var failedPoster = Snapshot();
        OnRetryHeroArtwork(this, new RoutedEventArgs());
        await Settle();
        var posterRetry = Snapshot();
        HeroFallbackCover.SourceKey = new("synthetic-scene");
        SetHeroArtwork(choice);
        await Settle();
        return new { effectsOff, missing, retry, noBanner, failedPoster, posterRetry, final = StageEvidence };

        async Task Settle()
        {
            DetailsRoot.UpdateLayout();
            await Task.Delay(120);
            UpdateHeroFrame(HeroFrame.ActualWidth);
            DetailsRoot.UpdateLayout();
            await Task.Delay(20);
        }
        object Snapshot()
        {
            var (overlaps, inside, texts) = VisualTree.MeasureText(HeroPlate, VisibleToPlate);
            return new
            {
                overlaps,
                inside,
                texts,
                state = StageEvidence,
                failureVisible = HeroArtworkFailure.Visibility == Visibility.Visible
            };
        }
        bool VisibleToPlate(DependencyObject? element)
        {
            while (element is not null && !ReferenceEquals(element, HeroPlate))
            {
                if (element is UIElement { Visibility: Visibility.Collapsed }) return false;
                element = VisualTreeHelper.GetParent(element);
            }
            return element is not null;
        }
    }
}
