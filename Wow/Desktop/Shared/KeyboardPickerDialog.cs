using Wow.Core.Localization;
namespace Wow.Desktop.Shared;

public sealed class KeyboardPickerDialog : Form
{
    private sealed record KeyChoice(string Label, string Value);
    private static readonly KeyChoice[][] Rows = BuildRows();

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
        ClientSize = new Size(760, 255);

        var label = DisplayKey(currentKey);
        Controls.Add(new Label
        {
            Text = string.IsNullOrWhiteSpace(label) ? UiText.Get("尚未选择按键") : UiText.Get("当前按键 ") + label,
            AutoSize = true, Location = new Point(15, 15)
        });
        Controls.Add(new Label { Text = "C = Ctrl，A = Alt", AutoSize = true, Location = new Point(485, 15) });

        for (var rowIndex = 0; rowIndex < Rows.Length; rowIndex++)
        {
            var x = 14;
            foreach (var choice in Rows[rowIndex])
            {
                var width = rowIndex < 3 ? 54 : 43;
                var button = new RoundedButton
                {
                    Text = choice.Label, Tag = choice.Value, AccessibleName = choice.Value,
                    Location = new Point(x, 44 + rowIndex * 33), Size = new Size(width, 29),
                    BackColor = SettingsPalette.Input, BorderColor = SettingsPalette.Outline, ForeColor = SettingsPalette.Text
                };
                button.Click += (_, _) =>
                {
                    SelectedKey = choice.Value;
                    DialogResult = DialogResult.OK;
                };
                Controls.Add(button);
                x += width + 6;
            }
        }

        var cancel = new RoundedButton
        {
            Text = UiText.Get("取消"), Name = "cancelKeySelection", DialogResult = DialogResult.Cancel,
            Size = new Size(80, 30), Location = new Point(663, 210)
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
        var letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ".Select(letter => new KeyChoice(letter.ToString(), letter.ToString())).ToArray();
        var backquote = ((char)96).ToString();
        return
        [
            numbers.Select(choice => new KeyChoice("C+" + choice.Label, "Ctrl+" + choice.Value)).ToArray(),
            numbers.Select(choice => new KeyChoice("A+" + choice.Label, "Alt+" + choice.Value)).ToArray(),
            numbers,
            [new(backquote, backquote), ..letters[..13]],
            letters[13..]
        ];
    }
}
