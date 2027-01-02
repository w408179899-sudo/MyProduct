using System;
using System.Collections.Generic;
using System.Drawing;
using System.Management;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed partial class HardwareInfo : Form
{
    readonly DataGridView grid = new DataGridView();
    readonly Button copy = new Button();
    readonly Label status = new Label();
    readonly List<string[]> rows = new List<string[]>();
    int errors;

    [STAThread]
    static void Main()
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new HardwareInfo());
    }

    HardwareInfo()
    {
        Text = "硬件指纹  ·  " + Environment.MachineName;
        Font = new Font("Microsoft YaHei UI", 10);
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(790, 640);
        MinimumSize = new Size(500, 350);
        BackColor = Color.White;
        Padding = new Padding(16);
        var footer = new Panel { Dock = DockStyle.Bottom, Height = 52, Padding = new Padding(0,12,0,0) };
        copy.Text = "复制全部";
        copy.Dock = DockStyle.Right;
        copy.Width = 118;
        copy.Enabled = false;
        copy.FlatStyle = FlatStyle.Flat;
        copy.FlatAppearance.BorderSize = 0;
        copy.BackColor = Color.FromArgb(25,93,175);
        copy.ForeColor = Color.White;
        copy.Click += delegate { CopyText(Report()); };

        status.Dock = DockStyle.Fill;
        status.TextAlign = ContentAlignment.MiddleLeft;
        status.Text = "正在读取本机信息…";
        footer.Controls.Add(status);
        footer.Controls.Add(copy);
        grid.Dock = DockStyle.Fill;
        grid.ReadOnly = true;
        grid.AllowUserToAddRows = grid.AllowUserToDeleteRows = grid.RowHeadersVisible = false;
        grid.AllowUserToResizeRows = false;
        grid.BackgroundColor = Color.White;
        grid.BorderStyle = BorderStyle.None;
        grid.GridColor = Color.FromArgb(223,230,239);
        grid.EnableHeadersVisualStyles = false;
        grid.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(228,237,249);
        grid.ColumnHeadersHeight = 36;
        grid.DefaultCellStyle.Padding = new Padding(6,4,6,4);
        grid.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
        grid.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(247,249,252);
        grid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells;
        grid.Columns.Add("key","项目");
        grid.Columns.Add("value",Environment.MachineName);
        grid.Columns[0].Width = 176;
        grid.Columns[1].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
        foreach (DataGridViewColumn col in grid.Columns) col.SortMode = DataGridViewColumnSortMode.NotSortable;
#if !TESTPROFILE
        grid.CellDoubleClick += delegate(object sender, DataGridViewCellEventArgs e) {
            if (e.RowIndex >= 0) CopyText(rows[e.RowIndex][1]);
        };
#endif
        Controls.Add(grid);
        Controls.Add(footer);
        Shown += async delegate {
            await Task.Run((Action)Collect);
            if (IsDisposed) return;
#if TESTPROFILE
            SetupTest();
            return;
#else
            foreach (var row in rows) {
                int i = grid.Rows.Add(row);
                if (row[1].Contains("占位值") || row[1].StartsWith("未读取"))
                    grid.Rows[i].Cells[1].Style.ForeColor = Color.DarkOrange;
            }
            grid.ClearSelection();
            status.Text = (errors > 0 ? "部分项目读取失败。 " : "") + "双击任意行复制该值，序列号请谨慎分享。";
            copy.Enabled = true;
#endif
        };
    }

    string Report()
    {
        var report = new StringBuilder("项目\t" + Environment.MachineName).AppendLine();
        foreach (var row in rows) report.AppendLine(row[0] + "\t" + row[1]);
        return report.ToString();
    }

    void CopyText(string value)
    {
        try { Clipboard.SetText(value); status.Text = "已复制到剪贴板"; }
        catch (System.Runtime.InteropServices.ExternalException) { status.Text = "剪贴板被占用，请重试。"; }
    }

    void Add(string key, object value)
    {
        string s = Regex.Replace(Convert.ToString(value), @"[\x00-\x1f]", " ").Trim();
        if (s.Length == 0) s = "未提供";
        else if (Regex.IsMatch(s, @"^(default string|to be filled by o\.e\.m\.?|none|system serial number|unknown|0{4,}|00000000-0000-0000-0000-000000000000|ffffffff-ffff-ffff-ffff-ffffffffffff)$", RegexOptions.IgnoreCase))
            s += "（占位值）";
        rows.Add(new [] {key,s});
    }

    void Read(string name, string query, Action<ManagementBaseObject,int> emit, bool optional = false)
    {
        try {
            int count = 0;
            using (var search = new ManagementObjectSearcher(query))
            using (var result = search.Get()) {
                foreach (ManagementBaseObject item in result)
                    using (item) emit(item, ++count);
            }
            if (count == 0 && !optional) Add(name,"未检测到");
        } catch (Exception ex) {
            ++errors;
            Add(name,"未读取到（" + ex.Message + "）");
        }
    }

    void Collect()
    {
        Read("CPU","SELECT Name,ProcessorId FROM Win32_Processor",(x,i) => {
            Add("CPU " + i,x["Name"]);
            Add("ProcessorId " + i,x["ProcessorId"]);
        });
        Read("主板","SELECT Manufacturer,Product,SerialNumber FROM Win32_BaseBoard",(x,i) => {
            Add("主板 " + i,x["Manufacturer"] + " " + x["Product"]);
            Add("主板序列号 " + i,x["SerialNumber"]);
        });
        Read("系统 UUID","SELECT UUID FROM Win32_ComputerSystemProduct",(x,i) => Add("系统 UUID",x["UUID"]));
        Read("硬盘","SELECT Index,Model,SerialNumber FROM Win32_DiskDrive",(x,i) => {
            string disk = "硬盘 " + x["Index"];
            Add(disk + " 型号",x["Model"]);
            Add(disk + " 序列号",x["SerialNumber"]);
        });
        Read("内存","SELECT TotalVisibleMemorySize FROM Win32_OperatingSystem",(x,i) =>
            Add("内存（系统可见）", (Convert.ToDouble(x["TotalVisibleMemorySize"]) / 1048576).ToString("0.0") + " GB"));
        var adapters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Action<ManagementBaseObject,int> display = (x,i) => {
            string n = Convert.ToString(x["Name"]).Trim();
            if (adapters.Add(n)) Add(Regex.IsMatch(n,"virtual|indirect|asklink|虚拟",RegexOptions.IgnoreCase)
                ? "虚拟显示适配器" : "显卡 / 显示适配器", n);
        };
        Read("显卡","SELECT Name FROM Win32_VideoController",display);
        Read("显示设备","SELECT Name,PNPClass FROM Win32_PnPEntity WHERE (PNPClass='Display' OR PNPClass='Monitor') AND Present=True",(x,i) => {
            if (Convert.ToString(x["PNPClass"]) == "Monitor") Add("显示器",x["Name"]);
            else display(x,i);
        },true);
        Read("操作系统","SELECT Caption,BuildNumber,OSArchitecture,InstallDate FROM Win32_OperatingSystem",(x,i) => {
            Add("操作系统",x["Caption"] + "  " + x["OSArchitecture"] + "  Build " + x["BuildNumber"]);
            Add("系统安装时间",x["InstallDate"] == null ? "" : ManagementDateTimeConverter.ToDateTime((string)x["InstallDate"]).ToString("yyyy-MM-dd HH:mm:ss"));
        });
    }
}
