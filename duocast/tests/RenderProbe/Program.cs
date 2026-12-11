using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace RenderProbe;

/// <summary>
/// 渲染探针：显示一个最小 WPF 窗口，同时记录
///   1) WPF 渲染层级（RenderCapability.Tier）
///   2) WPF 自己把窗口内容渲染成位图的结果（RenderTargetBitmap）
///   3) 窗口的合成状态
/// 目的：区分「WPF 画不出来」和「画出来了但显示层没上屏」。
/// </summary>
public static class Program
{
    private static readonly string OutDir = @"C:\Users\ASUS\WorkBuddy\2026-11-05-11-53-07\tests\RenderProbe";
    private static readonly List<string> Log = new();

    [STAThread]
    public static void Main()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

        var window = new Window
        {
            Title = "RenderProbe",
            Width = 1180,
            Height = 700,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Background = new SolidColorBrush(Color.FromRgb(0x0F, 0x0E, 0x0E))
        };

        var panel = new StackPanel { Margin = new Thickness(40) };

        panel.Children.Add(new TextBlock
        {
            Text = "RENDER PROBE OK · 渲染正常",
            FontSize = 34,
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            Foreground = new SolidColorBrush(Color.FromRgb(0xE8, 0xC2, 0x68))
        });

        // 三块高饱和色块：便于在截图上做像素判定
        var bars = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 24, 0, 0) };
        foreach (var (color, label) in new[]
                 {
                     (Color.FromRgb(0xFF, 0x00, 0x00), "RED"),
                     (Color.FromRgb(0x00, 0xFF, 0x00), "GREEN"),
                     (Color.FromRgb(0x00, 0x80, 0xFF), "BLUE")
                 })
        {
            bars.Children.Add(new Border
            {
                Width = 200,
                Height = 120,
                Margin = new Thickness(0, 0, 16, 0),
                Background = new SolidColorBrush(color),
                Child = new TextBlock
                {
                    Text = label,
                    FontSize = 20,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = Brushes.Black
                }
            });
        }

        panel.Children.Add(bars);
        window.Content = panel;

        var info = new TextBlock
        {
            Margin = new Thickness(40, 24, 40, 0),
            FontSize = 14,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(0xC9, 0xC3, 0xBA))
        };
        panel.Children.Add(info);

        window.Loaded += (_, _) =>
        {
            var tier = RenderCapability.Tier >> 16;
            var desc = tier switch
            {
                0 => "0 · 纯软件渲染",
                1 => "1 · 部分硬件加速",
                2 => "2 · 完整硬件加速",
                _ => tier + " · 未知"
            };

            Log.Add($"RenderCapability.Tier = {desc}（原始值 0x{RenderCapability.Tier:X}）");
            Log.Add($"ShaderRenderMode      = {RenderCapability.IsShaderEffectSoftwareRenderingSupported}");
            Log.Add($"进程渲染模式          = {RenderOptions.ProcessRenderMode}");
            Log.Add($"是否 DWM 合成          = {WindowChrome.DwmCompositionEnabled()}");

            info.Text = string.Join("\n", Log);

            // 给布局一次机会，再把窗口内容渲染成位图（绕开屏幕合成，纯 WPF 输出）
            window.Dispatcher.BeginInvoke(new Action(RenderToPng), DispatcherPriority.ApplicationIdle);
        };

        // 显示 12 秒足够外部截图，然后自己退出
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            Flush();
            app.Shutdown();
        };
        timer.Start();

        app.Run(window);
    }

    private static void RenderToPng()
    {
        try
        {
            var win = Application.Current.MainWindow ?? throw new InvalidOperationException("无主窗口");
            var w = (int)Math.Ceiling(win.ActualWidth);
            var h = (int)Math.Ceiling(win.ActualHeight);
            if (w <= 0 || h <= 0)
            {
                Log.Add($"RenderTargetBitmap 跳过：窗口尺寸 {w}x{h}");
                return;
            }

            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(win);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            var path = Path.Combine(OutDir, "self-render.png");
            using (var fs = File.Create(path))
            {
                encoder.Save(fs);
            }

            // 统计位图里有多少非背景色像素 —— 直接证明「WPF 到底画出了东西没有」
            var stride = rtb.PixelWidth * 4;
            var buffer = new byte[stride * rtb.PixelHeight];
            rtb.CopyPixels(buffer, stride, 0);

            long nonBg = 0;
            for (var i = 0; i + 3 < buffer.Length; i += 4)
            {
                // Pbgra32: B,G,R,A
                if (buffer[i] > 40 || buffer[i + 1] > 40 || buffer[i + 2] > 40)
                {
                    nonBg++;
                }
            }

            Log.Add($"RenderTargetBitmap {w}x{h} → {path}");
            Log.Add($"非背景像素 {nonBg:N0} / {(long)w * h:N0}（{nonBg * 100.0 / (w * (double)h):F1}%）");
        }
        catch (Exception ex)
        {
            Log.Add("RenderTargetBitmap 失败: " + ex.GetType().Name + " " + ex.Message);
        }
        finally
        {
            Flush();
        }
    }

    private static void Flush()
    {
        try
        {
            Directory.CreateDirectory(OutDir);
            File.WriteAllLines(Path.Combine(OutDir, "probe.txt"), Log);
        }
        catch
        {
            // 探针自身写不了日志就别捣乱
        }
    }
}

internal static class WindowChrome
{
    public static bool DwmCompositionEnabled()
    {
        try
        {
            return DwmIsCompositionEnabled(out var enabled) == 0 && enabled;
        }
        catch
        {
            return false;
        }
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmIsCompositionEnabled(out bool enabled);
}
