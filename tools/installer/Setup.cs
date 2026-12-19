// Copyright 2026 克里斯提亚娜/椰果柠檬冰茶
using System;
using System.Drawing;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyProduct("NanoBaker")]
[assembly: System.Reflection.AssemblyTitle("NanoBaker 安装器")]
[assembly: System.Reflection.AssemblyCompany("克里斯提亚娜/椰果柠檬冰茶")]
[assembly: System.Reflection.AssemblyCopyright("© 2026 克里斯提亚娜/椰果柠檬冰茶")]
[assembly: System.Reflection.AssemblyInformationalVersion(Release.Version)]

sealed class Setup : Form
{
    readonly TextBox project = new TextBox();
    readonly Label status = new Label();

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length == 2)
        {
            try { Console.WriteLine(PackageManager.Apply(args[1],args[0])); return 0; }
            catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; }
        }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new Setup());
        return 0;
    }

    Setup()
    {
        Text="NanoBaker  ·  工程管理";
        Font=new Font("Microsoft YaHei UI",10);
        ClientSize=new Size(630,336);
        FormBorderStyle=FormBorderStyle.FixedDialog;
        MaximizeBox=false;
        StartPosition=FormStartPosition.CenterScreen;
        AllowDrop=true;
        DragEnter+=(s,e)=>{ if(e.Data.GetDataPresent(DataFormats.FileDrop))e.Effect=DragDropEffects.Copy; };
        DragDrop+=(s,e)=>project.Text=((string[])e.Data.GetData(DataFormats.FileDrop))[0];

        var heading=new Label {Text="NanoBaker   "+Release.Version,Font=new Font(Font.FontFamily,14,FontStyle.Bold)};
        Add(heading,24,18,580,40);
        Add(new Label{Text="先关闭目标工程，再拖入或选择包含 Assets 和 Packages 的文件夹。"},24,67,580,26);
        Add(project,24,99,476,32);
        var open=new Button{Text="选择工程"};
        open.Click+=(s,e)=>{
            using(var dlg=new FolderBrowserDialog{Description="选择 Unity 工程根目录",ShowNewFolderButton=false})
                if(dlg.ShowDialog(this)==DialogResult.OK)project.Text=dlg.SelectedPath;
        };
        Add(open,506,96,100,33);
        ActionButton("安装 / 覆盖升级","install",24);
        ActionButton("恢复上一版","restore",221);
        ActionButton("卸载并备份","uninstall",418);
        status.Text="标准版内置 Glim 烘焙核心和 OIDN。光照体积组件可按需安装。\n升级或卸载会先备份原包到 GlimBackups，保留地图和烘焙结果。";
        Add(status,24,208,582,76);
        Add(new Label{Text="© 2026 克里斯提亚娜/椰果柠檬冰茶    ·    基于 Glim（z3y）", ForeColor=SystemColors.GrayText},24,293,582,28);
    }

    void Add(Control c,int x,int y,int w,int h)
    {
        c.SetBounds(x,y,w,h);
        Controls.Add(c);
    }

    void ActionButton(string label,string action,int x)
    {
        var button=new Button{Text=label};
        Add(button,x,149,188,41);
        button.Click+=(s,e)=>{
            if (string.IsNullOrWhiteSpace(project.Text)) {status.Text="请先选择 Unity 工程。";return;}
            string details=action=="uninstall"?"长期卸载前可在 Unity 的「工具 → NanoBaker」清理场景组件。保留的脚本或专用材质引用可能显示缺失，重装可恢复。":
                action=="restore"?"将恢复最近备份的包，当前包也会先备份。":"当前包及其中的本地修改将移入备份。";
            if (MessageBox.Show(this,project.Text+"\n\n"+details+"\n确认操作此工程？",label,
                MessageBoxButtons.OKCancel,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.OK)return;
            Enabled=false;
            UseWaitCursor=true;
            try {
                string message=PackageManager.Apply(project.Text,action);
                status.Text=message.Split('\n')[0];
                if(message.Contains("\n"))MessageBox.Show(this,message,Text,MessageBoxButtons.OK,MessageBoxIcon.Information);
            }
            catch(Exception ex) {MessageBox.Show(this,ex.Message,"操作未完成",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
            finally {Enabled=true;UseWaitCursor=false;}
        };
    }
}
