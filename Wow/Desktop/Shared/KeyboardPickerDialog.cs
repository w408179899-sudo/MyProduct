using Wow.Core.Localization;

namespace Wow.Desktop.Shared;

public sealed class KeyboardPickerDialog : Form
{
    private sealed record KeyChoice(string Label, string Value);
    private static readonly KeyChoice[][] Rows = BuildRows();
    private static readonly int[] RowOffsets = [4, 4, 0, 6, 7, 9];
    private const int KeyboardLeft = 19;
    private const int KeyWidth = 50;
    private const int KeyPitch = 56;

    public KeyboardPickerDialog(string? currentKey = null, string? title = null)
    {
        Text = title ?? UiText.Get("选择按键");
        Name = nameof(KeyboardPickerDialog);
        Font = new Font("Microsoft YaHei UI", 9);
        AutoScaleMode = AutoScaleMode.Font;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(760, 309);

        var label = DisplayKey(currentKey);
        Controls.Add(new Label
        {
            Text = string.IsNullOrWhiteSpace(label) ? UiText.Get("尚未选择按键") : UiText.Get("当前按键 ") + label,
            AutoSize = true, Location = new Point(KeyboardLeft, 16)
        });
        var hint = new Label { Text = "C = Ctrl   ·   A = Alt", AutoSize = true, Font = Font };
        hint.Location = new Point(ClientSize.Width - KeyboardLeft - hint.PreferredWidth, 16);
        Controls.Add(hint);

        for (var rowIndex = 0; rowIndex < Rows.Length; rowIndex++)
        {
            var x = KeyboardLeft + RowOffsets[rowIndex] * KeyPitch / 4;
            var y = 44 + rowIndex * 36 + (rowIndex >= 2 ? 5 : 0);
            foreach (var choice in Rows[rowIndex])
            {
                var button = new RoundedButton
                {
                    Text = choice.Label, Tag = choice.Value, AccessibleName = choice.Value,
                    Location = new Point(x, y), Size = new Size(KeyWidth, 29),
                    BackColor = choice.Label == label ? SettingsPalette.Selected : SettingsPalette.Input,
                    BorderColor = SettingsPalette.Outline, ForeColor = SettingsPalette.Text
                };
                button.Click += (_, _) =>
                {
                    SelectedKey = choice.Value;
                    DialogResult = DialogResult.OK;
                };
                Controls.Add(button);
                x += KeyPitch;
            }
        }

        var cancel = new RoundedButton
        {
            Text = UiText.Get("取消"), Name = "cancelKeySelection", DialogResult = DialogResult.Cancel,
            Size = new Size(80, 30), Location = new Point(ClientSize.Width - KeyboardLeft - 80, 268)
        };
        Controls.Add(cancel);
        CancelButton = cancel;
        DesktopTheme.Apply(this);
    }

    public string? SelectedKey { get; private set; }

    internal static string DisplayKey(string? key) => key is "Oem3" or "Backquote" ? ((char)96).ToString()
        : Rows.SelectMany(row => row).FirstOrDefault(choice => choice.Value == key)?.Label ?? key ?? "";

    private static KeyChoice[][] BuildRows()
    {
        var numbers = "1234567890".Select(digit => new KeyChoice(digit.ToString(), "D" + digit))
            .Concat([new("-", "OemMinus"), new("=", "OemPlus")]).ToArray();
        var backquote = ((char)96).ToString();
        return
        [
            numbers.Select(choice => new KeyChoice("C+" + choice.Label, "Ctrl+" + choice.Value)).ToArray(),
            numbers.Select(choice => new KeyChoice("A+" + choice.Label, "Alt+" + choice.Value)).ToArray(),
            [new(backquote, backquote), ..numbers],
            Letters("QWERTYUIOP"),
            Letters("ASDFGHJKL"),
            Letters("ZXCVBNM")
        ];

        static KeyChoice[] Letters(string row) =>
            row.Select(letter => new KeyChoice(letter.ToString(), letter.ToString())).ToArray();
    }
}
