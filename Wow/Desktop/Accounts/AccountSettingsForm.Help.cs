using Wow.Core.Localization;
using Wow.Desktop.Shared;

namespace Wow.Desktop.Accounts;

internal sealed partial class AccountSettingsForm
{
    private readonly ToolTip _settingsHelpTip = new();

    private Control SectionWithHelp(string title, string buttonName, string[] paragraphs, params Control[] rows)
    {
        var caption = UiText.Get(title);
        var heading = SettingsLayout.Heading(caption);
        heading.Anchor = AnchorStyles.Left;
        heading.Margin = new Padding(3, 0, 3, 0);

        var help = new RoundedButton
        {
            Name = buttonName, Text = "!", AccessibleName = UiText.Format("{0} · 查看说明", caption),
            Size = new Size(26, 26), Anchor = AnchorStyles.Right, Margin = Padding.Empty,
            CornerRadius = 13, ShadowDepth = 0, ForeColor = SettingsPalette.Border,
            BorderColor = SettingsPalette.Outline, CausesValidation = false
        };
        _settingsHelpTip.SetToolTip(help, help.AccessibleName);
        help.Click += (_, _) =>
        {
            var message = string.Join(Environment.NewLine + Environment.NewLine, paragraphs.Select(UiText.Get));
            ThemedMessage.Show(this, message, help.AccessibleName);
        };

        var header = new TableLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, RowCount = 1,
            Margin = new Padding(0, 0, 0, 2)
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.Controls.Add(heading, 0, 0);
        header.Controls.Add(help, 1, 0);
        return SettingsLayout.Section(header, rows);
    }
}
