using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace GuardCenter
{
    // Text boxes and WPF-UI lists pass the wheel to the page when they reach either end, so the
    // page suddenly moves. With this, the wheel stays in a box that can scroll.
    internal static class InnerScrollMouseWheelBehavior
    {
        private static bool initialized;

        public static void Initialize()
        {
            if (initialized)
            {
                return;
            }

            EventManager.RegisterClassHandler(typeof(ScrollViewer), UIElement.MouseWheelEvent,
                new MouseWheelEventHandler(ScrollViewer_MouseWheel));
            // The edge of a text box is outside its ScrollViewer.
            EventManager.RegisterClassHandler(typeof(TextBoxBase), UIElement.MouseWheelEvent,
                new MouseWheelEventHandler(TextBox_MouseWheel));
            initialized = true;
        }

        private static void ScrollViewer_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            var viewer = (ScrollViewer)sender;
            KeepWheelAtEnds(e, viewer.VerticalScrollBarVisibility, viewer.VerticalOffset, viewer.ScrollableHeight);
        }

        private static void TextBox_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            var box = (TextBoxBase)sender;
            KeepWheelAtEnds(e, box.VerticalScrollBarVisibility, box.VerticalOffset,
                box.ExtentHeight - box.ViewportHeight);
        }

        // Runs before the control scrolls itself, so it only takes the turns that would do nothing.
        private static void KeepWheelAtEnds(MouseWheelEventArgs e, ScrollBarVisibility scrollBar,
            double offset, double end)
        {
            bool canScroll = end > 0
                && (scrollBar == ScrollBarVisibility.Auto || scrollBar == ScrollBarVisibility.Visible);
            // Short content and single-line boxes have nothing to scroll, so the page moves.
            if (canScroll && (e.Delta > 0 ? offset <= 0 : offset >= end))
            {
                e.Handled = true;
            }
        }
    }
}
