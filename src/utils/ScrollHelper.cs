using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace LiveCaptionsTranslator.utils
{
    public static class ScrollHelper
    {
        // Makes `scroller` the one that scrolls `page`. The navigation view wraps every page in its
        // own ScrollViewer, which gives the page unlimited height: the page's ScrollViewer then has
        // nothing to scroll but still swallows the mouse wheel, so neither of them moves.
        public static void UseOwnScrollViewer(Page page, params ScrollViewer[] scrollers)
        {
            var disabled = new List<(ScrollViewer Viewer, ScrollBarVisibility Visibility)>();

            page.Loaded += (s, e) =>
            {
                if (disabled.Count > 0)
                    return;
                for (var parent = VisualTreeHelper.GetParent(page); parent != null;
                     parent = VisualTreeHelper.GetParent(parent))
                {
                    if (parent is ScrollViewer outer)
                    {
                        disabled.Add((outer, outer.VerticalScrollBarVisibility));
                        outer.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
                        outer.ScrollToTop();
                    }
                }
            };
            page.Unloaded += (s, e) =>
            {
                foreach (var (viewer, visibility) in disabled)
                    viewer.VerticalScrollBarVisibility = visibility;
                disabled.Clear();
            };

            // Scroll by the actual wheel delta, so precision touchpads (many small deltas) scroll
            // smoothly instead of jumping a few lines per event.
            foreach (var scroller in scrollers)
                AttachWheel(scroller);
        }

        // A virtualizing list scrolls in its own viewer, which is only there after the template is applied.
        public static void UseOwnScrollViewer(Page page, ListBox list, params ScrollViewer[] scrollers)
        {
            UseOwnScrollViewer(page, scrollers);
            page.Loaded += (s, e) =>
            {
                if (FindScrollViewer(list) is ScrollViewer viewer)
                    AttachWheel(viewer);
            };
        }

        public static ScrollViewer? FindScrollViewer(DependencyObject root)
        {
            if (root is ScrollViewer viewer)
                return viewer;
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                if (FindScrollViewer(VisualTreeHelper.GetChild(root, i)) is ScrollViewer found)
                    return found;
            }
            return null;
        }

        private static void AttachWheel(ScrollViewer scroller)
        {
            scroller.PreviewMouseWheel -= Scroller_PreviewMouseWheel;
            scroller.PreviewMouseWheel += Scroller_PreviewMouseWheel;
        }

        private static void Scroller_PreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
        {
            if (sender is not ScrollViewer scroller || e.Handled || scroller.ScrollableHeight <= 0)
                return;
            scroller.ScrollToVerticalOffset(scroller.VerticalOffset - e.Delta * 0.5);
            e.Handled = true;
        }
    }
}
