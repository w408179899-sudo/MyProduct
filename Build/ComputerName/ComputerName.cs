using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Management;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Win32;

sealed class ComputerNameTool : Form
{
    const string Backup = @"SOFTWARE\LocalComputerNameTool";
    readonly TextBox input = new TextBox();
    readonly Label info = new Label();
    readonly Button apply = new Button(), restore = new Button();
    readonly bool admin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    [STAThread]
    static void Main()
    {
        Application.EnableVisualStyles();
        Application.Run(new ComputerNameTool());
    }

    static string Saved()
    {
        return (string)Registry.GetValue(@"HKEY_LOCAL_MACHINE\" + Backup,"OriginalName",null);
    }

    static string Pending()
    {
        return (string)Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\ComputerName\ComputerName","ComputerName",null);
    }

    static bool Valid(string name)
    {
        return Regex.IsMatch(name,@"\A(?=.{1,15}\z)(?=.*[A-Za-z])[A-Za-z0-9]+(-[A-Za-z0-9]+)*\z");
    }

    ComputerNameTool()
    {
        Text = "计算机改名工具";
        Font = new Font("Microsoft YaHei UI",10);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(495,260);
        info.SetBounds(20,16,455,85);
        var hint = new Label {Text="新名称（1–15 位，英文、数字、短横线，至少一个字母）"};
        hint.SetBounds(20,106,460,26);
        input.SetBounds(20,135,452,30);
        apply.SetBounds(20,182,216,40);
        restore.SetBounds(256,182,216,40);
        apply.Text = admin ? "备份并改名" : "以管理员身份打开";
        restore.Text = "恢复首次备份的名称";
        var note = new Label {Text="仅修改计算机名，重启后生效。不会自动重启。"};
        note.SetBounds(20,230,460,26);
        Controls.AddRange(new Control[]{info,hint,input,apply,restore,note});
        input.Enabled = admin;
        apply.Click += delegate { Run(false); };
        restore.Click += delegate { Run(true); };
        RefreshState();
    }

    void RefreshState()
    {
        apply.Enabled = restore.Enabled = false;
        try {
            string saved = Saved(), pending = Pending();
            if (String.IsNullOrWhiteSpace(pending)) throw new Exception("无法核对待生效名称。");
            bool wait = !String.Equals(Environment.MachineName,pending,StringComparison.OrdinalIgnoreCase);
            info.Text = "当前名称    " + Environment.MachineName + "\r\n首次备份    " + (saved ?? "尚未备份")
                + "\r\n" + (wait ? "请先重启，待生效名称为 " + pending : "适用于未加入域的 Windows 电脑");
            apply.Enabled = !wait;
            restore.Enabled = admin && !wait && saved != null && !String.Equals(saved,pending,StringComparison.OrdinalIgnoreCase);
        } catch(Exception e) { info.Text = e.Message; }
    }

    void Run(bool undo)
    {
        try {
            if (!admin) {
                Process.Start(new ProcessStartInfo(Application.ExecutablePath){UseShellExecute=true,Verb="runas"});
                Close();
                return;
            }
            string old = Environment.MachineName;
            string target = undo ? Saved() : input.Text.Trim().ToUpperInvariant();
            if (String.IsNullOrEmpty(target) || (!undo && !Valid(target))) throw new Exception("请检查名称格式。");
            if (String.Equals(old,target,StringComparison.OrdinalIgnoreCase)) throw new Exception("名称相同，无需修改。");
            if (MessageBox.Show(this,"将 " + old + " 改为 " + target + "？\r\n请确认局域网内没有重名。重启后请使用新名称连接。","确认改名",MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            using (var pc = new ManagementObject("Win32_ComputerSystem.Name='" + old + "'")) {
                pc.Get();
                if (!(pc["PartOfDomain"] is bool) || (bool)pc["PartOfDomain"]) throw new Exception("仅支持已确认未加入域的电脑。");
                if (!String.Equals(old,Pending(),StringComparison.OrdinalIgnoreCase)) throw new Exception("名称状态已变化，请重启后重新打开。");
                using (var key = Registry.LocalMachine.CreateSubKey(Backup)) {
                    if (key.GetValue("OriginalName") == null) key.SetValue("OriginalName",old);
                    key.Flush();
                    if (String.IsNullOrWhiteSpace(Saved())) throw new Exception("备份失败。");
                }
                using (var args = pc.GetMethodParameters("Rename")) {
                    args["Name"] = target;
                    using (var result = pc.InvokeMethod("Rename",args,null)) {
                        int code = Convert.ToInt32(result["ReturnValue"]);
                        if (code != 0) throw new Win32Exception(code);
                    }
                }
                MessageBox.Show(this,"系统已接受改名，请手动重启后核对。");
            }
        } catch(Exception e) { MessageBox.Show(this,e.Message,"操作提示"); }
        finally { if (!IsDisposed) RefreshState(); }
    }
}
