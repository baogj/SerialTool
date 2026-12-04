using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using SerialTool.Features;

namespace SerialTool;

/// <summary>把 HoldStillDetector 接到接收区控件上：左键按住且几乎不动达到阈值后回调，松开后再回调。</summary>
internal static class HoldPauseUi
{
    public static void Attach(UIElement el, HoldStillDetector detector, Func<bool> checkboxPaused, Action enterFreeze, Action leaveFreeze)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Max(50, detector.ThresholdMs)) };
        Window? win = null;
        MouseButtonEventHandler? winUp = null;

        void DetachWin()
        {
            if (win != null && winUp != null) win.PreviewMouseLeftButtonUp -= winUp;
            win = null;
            winUp = null;
        }

        void Finish()
        {
            timer.Stop();
            DetachWin();
            if (detector.Release()) leaveFreeze();
        }

        timer.Tick += (_, _) =>
        {
            if (checkboxPaused())
            {
                timer.Stop();
                return;
            }
            if (detector.TryFreeze(DateTime.UtcNow))
            {
                timer.Stop();
                enterFreeze();
            }
            else if (!detector.IsPressed || detector.IsCancelled)
            {
                timer.Stop();
            }
        };

        el.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Left) return;
            if (detector.IsPressed) Finish();
            var p = e.GetPosition(el);
            detector.Press(p.X, p.Y, DateTime.UtcNow);
            if (checkboxPaused()) return;
            timer.Stop();
            timer.Interval = TimeSpan.FromMilliseconds(Math.Max(50, detector.ThresholdMs));
            timer.Start();
            DetachWin();
            win = Window.GetWindow(el);
            winUp = (_, ee) =>
            {
                if (ee.ChangedButton == MouseButton.Left) Finish();
            };
            if (win != null) win.PreviewMouseLeftButtonUp += winUp;
        };
        el.PreviewMouseMove += (_, _) =>
        {
            if (!detector.IsPressed) return;
            var p = Mouse.GetPosition(el);
            detector.Move(p.X, p.Y);
            if (detector.IsCancelled) timer.Stop();
        };

        if (el is FrameworkElement fe)
        {
            fe.Unloaded += (_, _) =>
            {
                timer.Stop();
                DetachWin();
                if (detector.IsPressed) Finish();
            };
        }
    }
}
