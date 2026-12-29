using System;

namespace AppGroup {
    // Captured at admission. Delay or extension changes must not change an open popup's exit path.
    internal static class PopupPolicy {
        internal static bool IsHover(string source, bool fromClick) =>
            !fromClick && string.Equals(source, "HoverOpen", StringComparison.OrdinalIgnoreCase);

        internal static bool SkipSlides(string source, bool fromClick, int delayMs) =>
            IsHover(source, fromClick) && delayMs >= 0 && delayMs <= 30;

        internal static int LeadingItems(int total, int columns) =>
            (int)Math.Min(Math.Max(0, total), 2L * Math.Max(1, columns));

        // Don't gate the first two rows on a slow network icon further down the list.
        internal const int MetadataBudgetMs = 100;
        internal const int RevealBudgetMs = 80;
    }
}
