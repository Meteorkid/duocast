// 复现并验证 DuoCast 的一个真实崩溃点：
//   旧写法 ContextMenu.ItemContainerStyle = <TargetType=MenuItem 的样式>
//   菜单里只要有一个 Separator，容器生成时就会抛
//   「用于类型"MenuItem"的样式不能应用于类型"Separator"」。
//   新写法把样式放进 Resources，按类型隐式匹配，两个类型各拿各的。
//
// 不依赖窗口：构造完 ContextMenu 后直接 Measure()，这条路径和真正展开菜单时
// 走的是同一段 ItemsControl.PrepareItemContainer。
using System.Windows;
using System.Windows.Controls;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        var menuItemStyle = BuildMenuItemStyle();
        var separatorStyle = BuildSeparatorStyle();

        var oldResult = TryMeasure("旧写法 ItemContainerStyle", () =>
        {
            var menu = new ContextMenu { ItemContainerStyle = menuItemStyle };
            Fill(menu);
            return menu;
        });

        var newResult = TryMeasure("新写法 Resources 隐式样式", () =>
        {
            var menu = new ContextMenu();
            menu.Resources.Add(typeof(MenuItem), menuItemStyle);
            Fill(menu, separatorStyle);
            return menu;
        });

        Console.WriteLine();
        Console.WriteLine("旧写法: " + oldResult);
        Console.WriteLine("新写法: " + newResult);
        return newResult.StartsWith("OK") && oldResult.StartsWith("抛异常") ? 0 : 1;
    }

    private static void Fill(ContextMenu menu, Style? separatorStyle = null)
    {
        menu.Items.Add(new MenuItem { Header = "耳机 (Realtek(R) Audio)" });
        menu.Items.Add(new MenuItem { Header = "扬声器 (Realtek(R) Audio)", IsChecked = true });
        // 分隔线的样式必须显式赋值：直接 Add(new Separator()) 时隐式样式不生效（实测 Height 仍为 NaN）。
        menu.Items.Add(separatorStyle == null ? new Separator() : new Separator { Style = separatorStyle });
        menu.Items.Add(new MenuItem { Header = "留空（不使用这一路）" });
    }

    private static string TryMeasure(string label, Func<ContextMenu> factory)
    {
        try
        {
            var menu = factory();
            menu.Measure(new Size(320, 400));
            menu.Arrange(new Rect(0, 0, 320, menu.DesiredSize.Height));

            // 顺带确认样式真的落到了各自类型上，而不是被跳过。
            var item = menu.Items.OfType<MenuItem>().First();
            var sep = menu.Items.OfType<Separator>().First();

            return string.Format(
                "OK · MenuItem.FontSize={0} · Separator.Height={1} · 期望 {2}/{3}",
                item.FontSize, sep.Height, "11.5", "1");
        }
        catch (Exception ex)
        {
            return "抛异常 · " + ex.GetType().Name + ": " + ex.Message;
        }
    }

    private static Style BuildMenuItemStyle()
    {
        var style = new Style(typeof(MenuItem));
        style.Setters.Add(new Setter(Control.FontSizeProperty, 11.5));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(12, 7, 12, 7)));
        style.Setters.Add(new Setter(Control.TemplateProperty, BuildMenuItemTemplate()));
        return style;
    }

    private static ControlTemplate BuildMenuItemTemplate()
    {
        var template = new ControlTemplate(typeof(MenuItem));
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, System.Windows.Media.Brushes.Transparent);
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));

        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(ContentPresenter.ContentSourceProperty, "Header");
        border.AppendChild(presenter);

        template.VisualTree = border;
        return template;
    }

    private static Style BuildSeparatorStyle()
    {
        var style = new Style(typeof(Separator));
        style.Setters.Add(new Setter(FrameworkElement.HeightProperty, 1.0));
        return style;
    }
}
