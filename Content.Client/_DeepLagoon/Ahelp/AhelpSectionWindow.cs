using System.Numerics;
using Content.Client.UserInterface.Controls;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;

namespace Content.Client._DeepLagoon.Ahelp;

public sealed class AhelpSectionWindow : FancyWindow
{
    private readonly Label _mentor = new();
    private readonly Label _admin = new();

    public AhelpSectionWindow(Action<bool> select)
    {
        Title = "Выбор раздела";
        MinSize = SetSize = new Vector2(560, 186);
        var row = new BoxContainer { SeparationOverride = 10, Margin = new Thickness(10) };
        ContentsContainer.AddChild(row);
        AddSection(true, _mentor, "#104C50", "#146366", "Механики, профессии", "и помощь новичкам");
        AddSection(false, _admin, "#612B34", "#79333E", "Нарушения правил, жалобы", "и проблемы в раунде");
        SetCounts(0, 0);

        void AddSection(bool mentor, Label title, string normal, string hover, string first, string second)
        {
            var button = new ContainerButton { HorizontalExpand = true, MinWidth = 248 };
            button.StyleBoxOverride = new StyleBoxFlat(Color.FromHex(normal));
            button.OnMouseEntered += _ => button.StyleBoxOverride = new StyleBoxFlat(Color.FromHex(hover));
            button.OnMouseExited += _ => button.StyleBoxOverride = new StyleBoxFlat(Color.FromHex(normal));
            var content = new BoxContainer
            {
                Orientation = BoxContainer.LayoutOrientation.Vertical, Margin = new Thickness(12),
                HorizontalAlignment = HAlignment.Center, VerticalAlignment = VAlignment.Center,
                Children = { title, new Label { Text = first }, new Label { Text = second } },
            };
            title.Margin = new Thickness(0, 0, 0, 8);
            foreach (var child in content.Children) child.HorizontalAlignment = HAlignment.Center;
            button.AddChild(content);
            button.OnPressed += _ => { Close(); select(mentor); };
            row.AddChild(button);
        }
    }

    public void SetCounts(int admin, int mentor)
    {
        _mentor.Text = "МЕНТОР" + (mentor > 0 ? $"  ● {mentor}" : "");
        _admin.Text = "АДМИНИСТРАТОР" + (admin > 0 ? $"  ● {admin}" : "");
    }
}
