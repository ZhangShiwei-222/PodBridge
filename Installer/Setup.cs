using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("PodBridge 安装程序")]
[assembly: AssemblyProduct("PodBridge")]
[assembly: AssemblyVersion("1.0.0.0")]

internal static class Setup
{
    static string InitialDirectory()
    {
        var cmd = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run","PodBridge",null) as string;
        if (cmd != null && cmd.StartsWith("\"") && cmd.IndexOf('"',1)>0)
        {
            var file=cmd.Split('"')[1];
            if (Path.GetFileName(file)=="PodBridge.exe" && File.Exists(file)) return Path.GetDirectoryName(file);
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Programs","PodBridge");
    }
    static string Install(string directory, bool fresh)
    {
        var target=Path.Combine(directory,"PodBridge.exe");
        if(File.Exists(target) && (fresh || FileVersionInfo.GetVersionInfo(target).ProductName!="PodBridge"))
            throw new IOException("目标文件已存在，无法安全替换。");
        Directory.CreateDirectory(directory);
        var temp=Path.Combine(directory,Guid.NewGuid().ToString("N")+".tmp");
        try
        {
            using(var input=Assembly.GetExecutingAssembly().GetManifestResourceStream("PodBridge.exe"))
            using(var file=new FileStream(temp,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
            using(var hash=SHA256.Create())
            {
                input.CopyTo(file);
                file.Position=0;
                if(BitConverter.ToString(hash.ComputeHash(file)).Replace("-","")!=Payload.Hash)
                    throw new InvalidDataException("程序文件校验失败。");
            }
            if (File.Exists(target) && !fresh)
            {
                var backup=target+"."+DateTime.Now.ToString("yyyyMMdd-HHmmssfff")+".bak";
                File.Replace(temp,target,backup);
            }
            else File.Move(temp,target);
            return target;
        }
        finally { if(File.Exists(temp)) File.Delete(temp); }
    }
    static void Shortcut(string folder,string target)
    {
        dynamic shell=Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        dynamic link=shell.CreateShortcut(Path.Combine(folder,"PodBridge.lnk"));
        link.TargetPath=target; link.WorkingDirectory=Path.GetDirectoryName(target);
        link.IconLocation=target+",0"; link.Save();
    }
    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            if(args.Length==2 && args[0]=="--extract")
            {
                Install(Path.GetFullPath(args[1]),true);
                return 0;
            }
            Application.EnableVisualStyles();
            using (var form=new Form { Text="PodBridge 1.0.0", ClientSize=new System.Drawing.Size(510,218),
                StartPosition=FormStartPosition.CenterScreen,FormBorderStyle=FormBorderStyle.FixedDialog,
                MaximizeBox=false,Font=new System.Drawing.Font("Microsoft YaHei UI",9) })
            {
                var heading=new Label {Text="选择安装位置",AutoSize=true,Left=22,Top=17,Font=new System.Drawing.Font("Microsoft YaHei UI",13)};
                var path=new TextBox { Text=InitialDirectory(),Left=24,Top=58,Width=370 };
                var choose=new Button {Text="浏览…",Left=402,Top=55,Width=84,Height=29};
                choose.Click+=delegate { using(var picker=new FolderBrowserDialog { SelectedPath=path.Text })
                    if(picker.ShowDialog()==DialogResult.OK) path.Text=picker.SelectedPath; };
                var info=new Label { Text="升级前请从托盘退出 PodBridge。保留配对、设置和电量记录。",AutoSize=true,Left=22,Top=95 };
                var desktop=new CheckBox { Text="创建桌面快捷方式",Checked=true,Left=24,Top=127,AutoSize=true };
                var install=new Button { Text="安装",Left=380,Top=164,Width=106,Height=34 };
                form.Controls.AddRange(new Control[]{heading,path,choose,info,desktop,install});
                install.Click+=delegate
                {
                    try
                    {
                        if (Process.GetProcessesByName("PodBridge").Length>0) throw new IOException("请先退出正在运行的 PodBridge。");
                        if(!Path.IsPathRooted(path.Text)) throw new IOException("请选择完整的安装路径。");
                        string target=Install(Path.GetFullPath(path.Text),false);
                        Shortcut(Environment.GetFolderPath(Environment.SpecialFolder.Programs),target);
                        if(desktop.Checked) Shortcut(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),target);
                        if(MessageBox.Show("安装完成。立即打开 PodBridge？","PodBridge",MessageBoxButtons.YesNo)==DialogResult.Yes)
                            Process.Start(target);
                        form.Close();
                    }
                    catch(Exception ex) { MessageBox.Show(ex.Message,"安装提示"); }
                };
                Application.Run(form);
            }
            return 0;
        }
        catch(Exception ex) { if(args.Length==0) MessageBox.Show(ex.Message,"安装未完成"); return 1; }
    }
}
