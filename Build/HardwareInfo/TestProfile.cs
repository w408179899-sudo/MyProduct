using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using System.Collections.Generic;
using System.Text;
using Microsoft.Win32;

internal sealed partial class HardwareInfo
{
    readonly string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "HardwareInfoTest","profile.tsv");
    readonly Random rng = new Random();

    void SetupTest()
    {
        Text = "硬件指纹测试  ·  仅在本窗口模拟";
        Width = Math.Min(1080, Screen.FromControl(this).WorkingArea.Width);
        CenterToScreen();
        try {
            using (var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine,RegistryView.Registry64))
            using (var k = hive.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography"))
                Add("MachineGuid",k.GetValue("MachineGuid"));
        } catch { Add("MachineGuid","未读取到"); }
        grid.ReadOnly = false;
        grid.Columns[0].ReadOnly = grid.Columns[1].ReadOnly = true;
        grid.Columns[1].HeaderText = "本机实测（只读）";
        grid.Columns.Add("test","模拟结果（可编辑）");
        grid.Columns[2].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
        grid.Columns[2].SortMode = DataGridViewColumnSortMode.NotSortable;
        grid.Columns[2].DefaultCellStyle.BackColor = Color.FromArgb(231,246,255);
        foreach (var r in rows) {
            string key = r[0];
            if (key.StartsWith("主板") || key.StartsWith("硬盘") || key == "系统 UUID" ||
                key == "操作系统" || key == "系统安装时间" || key == "MachineGuid")
                grid.Rows.Add(key,r[1],r[1]);
        }
        grid.EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2;
        grid.CurrentCell = grid[2,0];
        var bar = new FlowLayoutPanel {Dock=DockStyle.Bottom, Height=90, AutoScroll=true};
        Controls.Add(bar);
        grid.BringToFront();
        copy.Visible = false;
        status.Text = "编辑蓝色列。双击可修改，保存后下次打开自动加载。不会修改 Windows 或硬件。";
        ButtonFor(bar,"随机全部",delegate { Generate(""); });
        foreach (string category in new[]{"主板","硬盘","系统"}) {
            string c = category;
            ButtonFor(bar,"随机" + c,delegate { Generate(c); });
        }
        ButtonFor(bar,"保存测试值",SaveTest);
        ButtonFor(bar,"恢复本机值",delegate {
            if (File.Exists(path)) File.Delete(path);
            foreach (DataGridViewRow r in grid.Rows) r.Cells[2].Value = r.Cells[1].Value;
            status.Text = "已清除保存的模拟值。";
        });
        ButtonFor(bar,"复制模拟结果",delegate { CopyText(TestReport()); });
        try {
            if (File.Exists(path)) LoadTest();
        } catch(Exception e) { status.Text = "未加载测试值：" + e.Message; }
    }

    void ButtonFor(FlowLayoutPanel bar,string title, Action action)
    {
        var button = new Button {Text=title,AutoSize=true,Height=36};
        button.Click += delegate {
            try { grid.EndEdit(); action(); }
            catch(Exception e) { status.Text = e.Message; }
        };
        bar.Controls.Add(button);
    }

    void Generate(string group)
    {
        foreach (DataGridViewRow r in grid.Rows) {
            string k = (string)r.Cells[0].Value;
            string category = k.StartsWith("主板") || k == "系统 UUID" ? "主板" : k.StartsWith("硬盘") ? "硬盘" : "系统";
            if (group != "" && group != category) continue;
            string id = Guid.NewGuid().ToString("N").Substring(0,14).ToUpperInvariant();
            string v;
            if (k == "系统 UUID" || k == "MachineGuid") v = Guid.NewGuid().ToString();
            else if (k == "系统安装时间") v = DateTime.Now.AddSeconds(-rng.Next(86400,94608000)).ToString("yyyy-MM-dd HH:mm:ss");
            else if (k == "操作系统") v = rng.Next(2)==0 ? "Windows 11 Pro 64-bit Build 22631" : "Windows 10 Pro 64-bit Build 19045";
            else if (k.Contains("序列号")) v = id;
            else v = (category == "主板" ? "TEST Board " : "TEST SSD ") + id.Substring(0,6);
            r.Cells[2].Value = v;
        }
        status.Text = "已生成模拟值。点击“保存测试值”可在下次启动时继续使用。";
    }

    string TestReport()
    {
        var sb = new StringBuilder("项目\t模拟结果（测试）").AppendLine();
        foreach (DataGridViewRow r in grid.Rows)
            sb.AppendLine(r.Cells[0].Value + "\t" + Convert.ToString(r.Cells[2].Value).Replace('\t',' ').Replace('\r',' ').Replace('\n',' '));
        return sb.ToString();
    }

    void SaveTest()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllText(path,TestReport(),Encoding.UTF8);
        status.Text = "已保存到本机用户目录。仅本测试工具读取，恢复本机值可清除。";
    }

    void LoadTest()
    {
        var data = new Dictionary<string,string>();
        foreach (string line in File.ReadAllLines(path)) {
            var fields = line.Split('\t');
            if (fields.Length == 2) data[fields[0]] = fields[1];
        }
        foreach (DataGridViewRow r in grid.Rows) {
            string v;
            if (data.TryGetValue((string)r.Cells[0].Value,out v)) r.Cells[2].Value = v;
        }
        status.Text = "已加载上次保存的模拟结果。蓝色列可编辑，仅本窗口生效。";
    }
}
