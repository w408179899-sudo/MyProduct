namespace Wow.Desktop.Accounts;

internal static class AccountWindowLayout
{
    public static void ApplyFixedSize(Form form)
    {
        form.FormBorderStyle = FormBorderStyle.FixedSingle;
        form.MaximizeBox = false;
        form.Size = form.MinimumSize = form.MaximumSize = new Size(1363, 784);
    }
}
