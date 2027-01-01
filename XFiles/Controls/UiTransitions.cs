using System;
using System.Numerics;
using Windows.UI.Composition;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Hosting;

namespace XFiles.Controls
{
    /// <summary>
    /// GPU-accelerated Windows.UI.Composition UI transitions (locked 60 FPS on the DWM
    /// compositor thread, zero layout cost, zero input latency).
    /// </summary>
    internal static class UiTransitions
    {
        private static CubicBezierEasingFunction CreateEaseOut(Compositor c) =>
            c.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.30f, 1.0f));

        private static void SetCenterPointIfMeasured(Visual visual, UIElement element, out bool hasSize)
        {
            if (element is FrameworkElement fe && fe.ActualWidth > 1 && fe.ActualHeight > 1)
            {
                visual.CenterPoint = new Vector3((float)(fe.ActualWidth * 0.5), (float)(fe.ActualHeight * 0.5), 0f);
                hasSize = true;
            }
            else
            {
                hasSize = false;
            }
        }

        /// <summary>
        /// Smooth zoom + fade when entering fullscreen (video, audio, image, PDF).
        /// </summary>
        public static void FullscreenEnter(UIElement panel, int durationMs = 240)
        {
            if (panel == null) return;
            try
            {
                var visual = ElementCompositionPreview.GetElementVisual(panel);
                var c = visual.Compositor;
                var ease = CreateEaseOut(c);
                var dur = TimeSpan.FromMilliseconds(durationMs);

                var opacity = c.CreateScalarKeyFrameAnimation();
                opacity.InsertKeyFrame(0.0f, 0.0f);
                opacity.InsertKeyFrame(1.0f, 1.0f, ease);
                opacity.Duration = TimeSpan.FromMilliseconds(Math.Min(durationMs, 180));
                visual.StartAnimation("Opacity", opacity);

                SetCenterPointIfMeasured(visual, panel, out bool hasSize);
                if (hasSize)
                {
                    var scale = c.CreateVector3KeyFrameAnimation();
                    scale.InsertKeyFrame(0.0f, new Vector3(0.94f, 0.94f, 1.0f));
                    scale.InsertKeyFrame(1.0f, Vector3.One, ease);
                    scale.Duration = dur;
                    visual.StartAnimation("Scale", scale);
                }
            }
            catch (Exception ex)
            {
                Log.Verb("UiTransitions.FullscreenEnter failed: {Msg}", ex.Message);
            }
        }

        /// <summary>
        /// Smooth settle when returning from fullscreen back to the Miller-column browser
        /// and embedded preview (zero-gap friendly — runs immediately after handoff).
        /// </summary>
        public static void ReturnFromFullscreen(UIElement columnsGrid, UIElement previewPanel = null)
        {
            try
            {
                if (columnsGrid != null)
                {
                    var gridVisual = ElementCompositionPreview.GetElementVisual(columnsGrid);
                    var c = gridVisual.Compositor;
                    var ease = CreateEaseOut(c);

                    var opacity = c.CreateScalarKeyFrameAnimation();
                    opacity.InsertKeyFrame(0.0f, 0.65f);
                    opacity.InsertKeyFrame(1.0f, 1.0f, ease);
                    opacity.Duration = TimeSpan.FromMilliseconds(200);
                    gridVisual.StartAnimation("Opacity", opacity);

                    SetCenterPointIfMeasured(gridVisual, columnsGrid, out bool hasSize);
                    if (hasSize)
                    {
                        var scale = c.CreateVector3KeyFrameAnimation();
                        scale.InsertKeyFrame(0.0f, new Vector3(1.028f, 1.028f, 1.0f));
                        scale.InsertKeyFrame(1.0f, Vector3.One, ease);
                        scale.Duration = TimeSpan.FromMilliseconds(220);
                        gridVisual.StartAnimation("Scale", scale);
                    }
                }

                if (previewPanel != null && previewPanel.Visibility == Visibility.Visible)
                {
                    var prevVisual = ElementCompositionPreview.GetElementVisual(previewPanel);
                    var c = prevVisual.Compositor;
                    var ease = CreateEaseOut(c);
                    SetCenterPointIfMeasured(prevVisual, previewPanel, out bool hasSize);
                    if (hasSize)
                    {
                        var scale = c.CreateVector3KeyFrameAnimation();
                        scale.InsertKeyFrame(0.0f, new Vector3(1.06f, 1.06f, 1.0f));
                        scale.InsertKeyFrame(1.0f, Vector3.One, ease);
                        scale.Duration = TimeSpan.FromMilliseconds(230);
                        prevVisual.StartAnimation("Scale", scale);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Verb("UiTransitions.ReturnFromFullscreen failed: {Msg}", ex.Message);
            }
        }

        /// <summary>
        /// Crisp pop-in for menus, action sheets, and modal dialogs (slide up + scale + fade).
        /// </summary>
        public static void OverlayPopIn(UIElement overlay, int durationMs = 200)
        {
            if (overlay == null) return;
            try
            {
                ElementCompositionPreview.SetIsTranslationEnabled(overlay, true);
                var visual = ElementCompositionPreview.GetElementVisual(overlay);
                var c = visual.Compositor;
                var ease = CreateEaseOut(c);
                var dur = TimeSpan.FromMilliseconds(durationMs);

                var opacity = c.CreateScalarKeyFrameAnimation();
                opacity.InsertKeyFrame(0.0f, 0.0f);
                opacity.InsertKeyFrame(1.0f, 1.0f, ease);
                opacity.Duration = TimeSpan.FromMilliseconds(Math.Min(durationMs, 150));
                visual.StartAnimation("Opacity", opacity);

                var translate = c.CreateScalarKeyFrameAnimation();
                translate.InsertKeyFrame(0.0f, 16.0f);
                translate.InsertKeyFrame(1.0f, 0.0f, ease);
                translate.Duration = dur;
                visual.StartAnimation("Translation.Y", translate);

                SetCenterPointIfMeasured(visual, overlay, out bool hasSize);
                if (hasSize)
                {
                    var scale = c.CreateVector3KeyFrameAnimation();
                    scale.InsertKeyFrame(0.0f, new Vector3(0.96f, 0.96f, 1.0f));
                    scale.InsertKeyFrame(1.0f, Vector3.One, ease);
                    scale.Duration = dur;
                    visual.StartAnimation("Scale", scale);
                }
            }
            catch (Exception ex)
            {
                Log.Verb("UiTransitions.OverlayPopIn failed: {Msg}", ex.Message);
            }
        }

        /// <summary>
        /// Subtle slide-up + fade when revealing new content in the preview column.
        /// </summary>
        public static void PreviewReveal(UIElement panel)
        {
            if (panel == null) return;
            try
            {
                ElementCompositionPreview.SetIsTranslationEnabled(panel, true);
                var visual = ElementCompositionPreview.GetElementVisual(panel);
                var c = visual.Compositor;
                var ease = CreateEaseOut(c);

                var opacity = c.CreateScalarKeyFrameAnimation();
                opacity.InsertKeyFrame(0.0f, 0.25f);
                opacity.InsertKeyFrame(1.0f, 1.0f, ease);
                opacity.Duration = TimeSpan.FromMilliseconds(140);
                visual.StartAnimation("Opacity", opacity);

                var translate = c.CreateScalarKeyFrameAnimation();
                translate.InsertKeyFrame(0.0f, 10.0f);
                translate.InsertKeyFrame(1.0f, 0.0f, ease);
                translate.Duration = TimeSpan.FromMilliseconds(160);
                visual.StartAnimation("Translation.Y", translate);
            }
            catch (Exception ex)
            {
                Log.Verb("UiTransitions.PreviewReveal failed: {Msg}", ex.Message);
            }
        }

        /// <summary>
        /// Crisp scale pop for OSD badges (PLAY, PAUSE, HDR10, Next/Prev track info).
        /// </summary>
        public static void OsdPop(UIElement osd)
        {
            if (osd == null) return;
            try
            {
                var visual = ElementCompositionPreview.GetElementVisual(osd);
                var c = visual.Compositor;
                var ease = CreateEaseOut(c);
                SetCenterPointIfMeasured(visual, osd, out bool hasSize);
                if (!hasSize) return;

                var scale = c.CreateVector3KeyFrameAnimation();
                scale.InsertKeyFrame(0.0f, new Vector3(0.92f, 0.92f, 1.0f));
                scale.InsertKeyFrame(1.0f, Vector3.One, ease);
                scale.Duration = TimeSpan.FromMilliseconds(160);
                visual.StartAnimation("Scale", scale);
            }
            catch (Exception ex)
            {
                Log.Verb("UiTransitions.OsdPop failed: {Msg}", ex.Message);
            }
        }
    }
}
