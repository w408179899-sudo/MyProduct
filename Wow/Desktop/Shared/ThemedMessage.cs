using Wow.Core.Localization;
namespace Wow.Desktop.Shared;

internal static class ThemedMessage
{
    public static DialogResult Show(IWin32Window? owner, string message, string caption,
        MessageBoxButtons buttons = MessageBoxButtons.OK, MessageBoxIcon icon = MessageBoxIcon.None,
        MessageBoxDefaultButton defaultButton = MessageBoxDefaultButton.Button1)
    {
        (string Text, DialogResult Result)[] choices = buttons switch
        {
            MessageBoxButtons.OK => [(UiText.Get("确定"), DialogResult.OK)],
            MessageBoxButtons.OKCancel => [(UiText.Get("确定"), DialogResult.OK), (UiText.Get("取消"), DialogResult.Cancel)],
            MessageBoxButtons.YesNo => [(UiText.Get("是"), DialogResult.Yes), (UiText.Get("否"), DialogResult.No)],
            MessageBoxButtons.YesNoCancel => [(UiText.Get("是"), DialogResult.Yes), (UiText.Get("否"), DialogResult.No), (UiText.Get("取消"), DialogResult.Cancel)],
            _ => throw new ArgumentOutOfRangeException(nameof(buttons))
        };

        var symbol = icon switch
        {
            MessageBoxIcon.Error => SystemIcons.Error,
            MessageBoxIcon.Warning => SystemIcons.Warning,
            MessageBoxIcon.Question => SystemIcons.Question,
            MessageBoxIcon.Information => SystemIcons.Information,
            _ => null
        };
        using var bitmap = symbol?.ToBitmap();
        using var dialog = new Form
        {
            Name = "themedMessageDialog", Text = caption,
            StartPosition = owner is null ? FormStartPosition.CenterScreen : FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog, AutoScaleMode = AutoScaleMode.Dpi,
            Font = new Font("Microsoft YaHei UI", 10),
            ShowInTaskbar = false, MinimizeBox = false, MaximizeBox = false,
            ControlBox = buttons != MessageBoxButtons.YesNo
        };

        const int textWidth = 420;
        const int maxMessageHeight = 216;
        var size = TextRenderer.MeasureText(message, dialog.Font, new Size(textWidth, 0),
            TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
        dialog.ClientSize = new Size(textWidth + 56 + (bitmap is null ? 0 : 44),
            Math.Clamp(size.Height + 26, 74, maxMessageHeight + 26) + 80);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new Padding(14) };
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        dialog.Controls.Add(root);
        var content = new TableLayoutPanel { BackColor = SettingsPalette.Surface, RowCount = 1,
            ColumnCount = bitmap is null ? 1 : 2 };
        if (bitmap is not null)
        {
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 44));
            content.Controls.Add(new PictureBox { Image = bitmap, Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.CenterImage }, 0, 0);
        }
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        Control body = size.Height > maxMessageHeight
            ? new TextBox { Text = message, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill }
            : new Label { Text = message, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false };
        content.Controls.Add(body, content.ColumnCount - 1, 0);
        root.Controls.Add(DesktopTheme.Card(content, SettingsPalette.Surface, new Padding(10, 8, 10, 9)), 0, 0);

        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false, Padding = new Padding(0, 6, 0, 0), Margin = Padding.Empty };
        var index = defaultButton switch
        {
            MessageBoxDefaultButton.Button2 => 1,
            MessageBoxDefaultButton.Button3 => 2,
            _ => 0
        };
        var controls = choices.Select((choice, position) =>
        {
            var button = DesktopTheme.Button(choice.Text, "message" + choice.Result, primary: position == 0);
            button.DialogResult = choice.Result;
            return button;
        }).ToArray();
        actions.Controls.AddRange(controls.Reverse().ToArray());
        root.Controls.Add(actions, 0, 1);
        dialog.AcceptButton = controls[Math.Min(index, controls.Length - 1)];
        dialog.CancelButton = controls.FirstOrDefault(button => button.DialogResult == DialogResult.Cancel)
            ?? (buttons == MessageBoxButtons.OK ? controls[0] : null);
        DesktopTheme.Apply(dialog);

        if (owner is Control control && control.FindForm() is Form window) owner = window;
        return owner is null ? dialog.ShowDialog() : OwnedDialogs.Show(dialog, owner);
    }
}
