using System.Diagnostics;
using System.Security.Cryptography;
using Wow.Core.Hunting;
using Wow.Core.Localization;
using Wow.Core.Skills;
using Wow.Desktop.Shared;
using Wow.Infrastructure.Paths;

namespace Wow.Desktop.Accounts;

internal sealed class ModelCenterForm : Form
{
    private static string T(string cn,string en)=>UiText.Language==UiText.English?en:cn;
    private static readonly ModelLibrary Library=ModelLibrary.Default;
    private readonly ListView _list=new(){View=View.Details,Dock=DockStyle.Fill,FullRowSelect=true,GridLines=true};
    private readonly TextBox _summary=new(){ReadOnly=true,Multiline=true,Dock=DockStyle.Fill,ScrollBars=ScrollBars.Vertical};
    private readonly Label _heading=new(){AutoSize=true,Padding=new(4,7,0,4)};
    private readonly FlowLayoutPanel _bar=new(){AutoSize=true,Dock=DockStyle.Fill};
    private readonly Dictionary<string,string> _embedded=new();
    private long _version;
    private bool _busy;
    internal ModelCenterForm()
    {
        Text=T("AI 模型管理","AI model manager");
        StartPosition=FormStartPosition.CenterParent;
        ClientSize=new(900,630);
        MinimumSize=new(760,570);
        AutoScaleMode=AutoScaleMode.Dpi;
        var layout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=5,Padding=new(12)};
        layout.ColumnStyles.Add(new(SizeType.Percent,100));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.Percent,100));
        layout.RowStyles.Add(new(SizeType.Absolute,100));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        Controls.Add(layout);
        layout.Controls.Add(_heading,0,0);
        layout.Controls.Add(_list,0,1);
        layout.Controls.Add(_summary,0,2);
        layout.Controls.Add(_bar,0,3);
        _list.Columns.Add(T("模型","Model"),265);
        _list.Columns.Add(T("使用来源","Source"),170);
        _list.Columns.Add(T("生效版本摘要","Selected revision"),220);
        _list.Columns.Add(T("上个版本","Previous"),180);
        var feed=new TextBox{Dock=DockStyle.Fill,Text=ModelUpdates.Feed,PlaceholderText=T("可选的 HTTPS 模型包地址，留空并保存可停止订阅","Optional HTTPS model ZIP URL. Clear and save to unsubscribe.")};
        var line=new TableLayoutPanel{Dock=DockStyle.Fill,AutoSize=true,ColumnCount=2};
        line.ColumnStyles.Add(new(SizeType.Percent,100));
        line.ColumnStyles.Add(new(SizeType.AutoSize));
        line.Controls.Add(feed,0,0);
        var subscribe=DesktopTheme.Button(T("保存并检查更新","Save and check"),"modelFeed");
        subscribe.Click+=async (_,_)=>{var url=feed.Text.Trim();await Work(async ()=>{
            await ModelUpdates.Subscribe(url,CancellationToken.None);
            return T("更新地址已保存","Feed saved");});};
        line.Controls.Add(subscribe,1,0);
        layout.Controls.Add(line,0,4);
        void Add(string caption,string id,Action click)
        {
            var button=DesktopTheme.Button(caption,id);
            button.Click+=(_,_)=>click();
            _bar.Controls.Add(button);
        }
        Add(T("刷新","Refresh"),"modelsRefresh",RefreshList);
        Add(T("安装升级包","Install ZIP"),"modelsInstall",()=>{
            using var dialog=new OpenFileDialog{Filter="Model ZIP|*.zip"};
            if(dialog.ShowDialog(this)==DialogResult.OK)
                Run(()=>T("已选用版本 ","Selected ")+Library.Install(ModelLibrary.ReadFile(dialog.FileName)));
        });
        Add(T("回滚版本","Roll back"),"modelsUndo",()=>{
            if(Confirm(T("切换回上一个模型版本？","Restore previous models?")))
                Run(()=>T("已回滚至 ","Restored ")+Library.Rollback());
        });
#if DEBUG
        if(ModelWorkshop.Available)
        {
            Add("导入客户数据","modelsIngest",()=>{
                using var picker=new OpenFileDialog{Filter="V2 / V3|*.jsonl.gz",Multiselect=true};
                if(picker.ShowDialog(this)!=DialogResult.OK) return;
                var paths=picker.FileNames;
                var owner=Microsoft.VisualBasic.Interaction.InputBox("同一客户始终使用同一英文或数字代号。不要混选多个客户。","客户代号").Trim();
                if(owner.Length>0) Run(()=>{
                    int added=ModelWorkshop.Import(owner,paths);
                    return $"新增 {added} 份数据。"+Environment.NewLine+ModelWorkshop.Train();
                });
            });
            Add("训练并更新本地","modelsTrain",()=>Run(()=>ModelWorkshop.Train()));
            Add("独立验收","modelsValidate",()=>{
                var ids=Microsoft.VisualBasic.Interaction.InputBox("输入验证客户和最终留验客户代号，以逗号分隔。其他客户用于训练。","挂机模型验收").Split(',',StringSplitOptions.TrimEntries);
                if(ids.Length==2) Run(()=>ModelWorkshop.ValidateCustomers(ids[0],ids[1]));
            });
            Add("发布战斗版","modelsPromote",()=>{
                var id=_version;
                if(Confirm("确认已复核本地实战表现？将选用当前战斗和连招模型，写入下次客户包。"))
                    Run(()=>ModelWorkshop.Publish(id,null));
            });
            Add("发布挂机版","modelsPublishHunt",()=>{
                using var picker=new FolderBrowserDialog{InitialDirectory=Path.Combine(ModelWorkshop.Work,"validation"),Description="选择已验收轮次目录"};
                if(picker.ShowDialog(this)!=DialogResult.OK || !Confirm("将本轮通过独立验收的挂机模型加入客户包？"))return;
                var path=picker.SelectedPath;
                Run(()=>ModelWorkshop.Publish(_version,path));
            });
            Add("版本目录","modelsFolder",()=>{
                Directory.CreateDirectory(ModelWorkshop.Work);
                Process.Start(new ProcessStartInfo(ModelWorkshop.Work){UseShellExecute=true});
            });
            var auto=new CheckBox{Text="自动训练并更新本地",AutoSize=true,Checked=ModelWorkshop.Automatic,Margin=new(8,10,4,0)};
            auto.CheckedChanged+=(_,_)=>ModelWorkshop.Automatic=auto.Checked;
            _bar.Controls.Add(auto);
            if(File.Exists(ModelWorkshop.Report)) _summary.Text=File.ReadAllText(ModelWorkshop.Report);
        }
#endif
        foreach(var slot in ModelBundle.Slots.Values.Distinct().Prepend("Sequence").Prepend("Combat"))
        {
            var name=slot switch {"Combat"=>RogueLearningModel.ResourceName,"Sequence"=>CombatSequenceModel.Resource,_=>"Wow.Hunt"+slot+".json"};
            using var stream=typeof(ModelBundle).Assembly.GetManifestResourceStream(name);
            _embedded[slot]=stream==null?"":Convert.ToHexString(SHA256.HashData(stream))[..16];
        }
        FormClosing+=(_,e)=>e.Cancel=_busy && e.CloseReason==CloseReason.UserClosing;
        RefreshList();
    }

    private bool Confirm(string prompt)=>MessageBox.Show(this,prompt,Text,MessageBoxButtons.YesNo,
        MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)==DialogResult.Yes;
    private void Run(Func<string> job)=>_=Work(()=>Task.Run(job));
    private async Task Work(Func<Task<string>> job)
    {
        if(_busy) return;
        _busy=true;
        Enabled=false;
        _summary.Text=T("正在处理，请稍候…","Working…");
        try {_summary.Text=await job(); RefreshList();}
        catch(Exception e){_summary.Text=e.Message;}
        finally{Enabled=true; _busy=false;}
    }
    private void RefreshList()
    {
        try
        {
            var state=Library.State();
            var current=Library.Load(state.Active);
            var previous=Library.Load(state.Previous);
            _version=state.Active;
            ModelLibrary.Activate(current);
            _heading.Text=T("已选择 ","Selected ")+(_version==0?T("内置版","Built-in"):_version.ToString())+
                T("    各账号将在战斗和整备结束后切换","    Accounts switch after combat and maintenance");
            _list.Items.Clear();
            foreach(var (slot,revision) in _embedded)
            {
                var selected=current?.Manifest.Files.GetValueOrDefault(slot);
                var label=UiText.Language==UiText.English?slot:slot switch
                {
                    "Combat"=>"战斗技能","Sequence"=>"技能连招","Loss"=>"掉血风险","Exit"=>"脱离危险区",
                    "Retreat"=>"撤退","Target"=>"选怪","Pressure"=>"战斗压力","Pull"=>"拉怪","Shift"=>"移位",
                    "RouteLoss"=>"路线损血","Clearance"=>"主动清理","Patrol"=>"巡逻怪","Area"=>"更换区域",
                    "Cycle"=>"战斗周期","Approach"=>"接近目标","SwitchRisk"=>"换怪风险","Return"=>"返程",
                    "Respawn"=>"刷新","Place"=>"地点风险","Leg"=>"路段","Trail"=>"撤退路线","Pack"=>"聚怪",
                    "Finish"=>"收尾","Capacity"=>"承伤能力",_=>slot
                };
                var source=selected!=null ? current!.Manifest.Channel=="stable"?T("稳定版","Stable"):T("本地试用","Local"):
                    revision==""?T("暂无模型","Unavailable"):T("内置","Built-in");
                _list.Items.Add(new ListViewItem(new[]{label,source,selected?[..16]??revision,
                    previous?.Manifest.Files.GetValueOrDefault(slot)?[..16]??revision}));
            }
        }
        catch(Exception e){_summary.Text=e.Message;}
    }
}
