using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using Microsoft.Win32;

[assembly: AssemblyTitle("DeskLink")]
[assembly: AssemblyProduct("DeskLink")]
[assembly: AssemblyDescription("DeskLink")]
[assembly: AssemblyVersion("3.1.3.0")]
[assembly: AssemblyFileVersion("3.1.3.0")]

internal sealed class Manager {
    public Window W;
    List<Machine> all;
    Machine current;
    bool busy,dirty;
    Route previous;
    T Get<T>(string key) where T:class{return (T)W.FindName(key);}
    TextBox Box(string name){return Get<TextBox>(name);}
    TextBlock Text(string name){return Get<TextBlock>(name);}
    Button Btn(string name){return Get<Button>(name);}
    ListBox List{get{return Get<ListBox>("Hosts");}}
    ComboBox Modes{get{return Get<ComboBox>("Mode");}}
    CheckBox Silent{get{return Get<CheckBox>("Silent");}}
    ToggleButton Advanced{get{return Get<ToggleButton>("Advanced");}}
    static readonly Route[] UiModes={Route.Auto,Route.Terminal,Route.Windows};
    Route SelectedRoute(){int i=Modes.SelectedIndex;return (i>=0 && i<UiModes.Length)?UiModes[i]:Route.Auto;}
    static int ModeToIndex(Route r){return r==Route.Windows?2:(r==Route.Terminal?1:0);}
    string LaunchLabel(){return SelectedRoute()==Route.Terminal?"打开 SSH 终端":"打开远程桌面";}
    void ResizeLayout(){
        bool narrow=W.ActualWidth>0&&W.ActualWidth<975;
        Get<ColumnDefinition>("Sidebar").Width=new GridLength(narrow?238:278);
        Get<FrameworkElement>("Inner").Margin=new Thickness(narrow?17:34,5,narrow?17:34,20);
        var art=Get<Viewbox>("Monitor");art.Width=narrow?80:116;art.Height=narrow?70:96;
        Visible("CopyText",!narrow);
        Btn("Connect").MinWidth=narrow?136:156;
        Btn("Transfer").Padding=narrow?new Thickness(12,0,12,0):new Thickness(16,0,16,0);
        Btn("Save").MinWidth=narrow?66:86;
    }
    void Visible(string name,bool yes){Get<UIElement>(name).Visibility=yes?Visibility.Visible:Visibility.Collapsed;}
    string Value(string name){return Box(name).Text.Trim();}
    public Manager(){
        all=Profiles.Load();
        using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("main.xaml"))W=(Window)XamlReader.Load(stream);
        Brand.ApplyToWindow(W);
        W.Height=Math.Min(W.Height,SystemParameters.WorkArea.Height-12);
        W.Width=Math.Min(W.Width,SystemParameters.WorkArea.Width-12);
        W.SizeChanged+=delegate{ResizeLayout();};
        Btn("Exit").Click+=delegate{W.Close();};
        Btn("Export").Click+=delegate{Attempt(delegate{
            if(dirty)throw new Exception("请先保存正在编辑的机器，再导出配置。");
            if(all.Count==0)throw new Exception("暂无已保存的机器。");
            var dialog=new SaveFileDialog{Title="导出机器列表（含地址、用户名和密钥路径，不含密码或密钥内容）",FileName="DeskLink-我的机器.xml",DefaultExt=".xml",Filter="机器列表 (*.xml)|*.xml"};
            if(dialog.ShowDialog(W)!=true)return;
            if(string.Equals(dialog.FileName,Profiles.FilePath,StringComparison.OrdinalIgnoreCase))throw new Exception("请选择当前配置文件之外的导出位置。");
            Profiles.WriteTo(dialog.FileName,all,false);
            Text("Status").Text="已导出 "+all.Count+" 台";
        });};
        Btn("Import").Click+=delegate{Attempt(delegate{
            if(!Discard())return;
            var dialog=new OpenFileDialog{Title="导入可信的机器列表",Filter="机器列表 (*.xml)|*.xml",CheckFileExists=true};
            if(dialog.ShowDialog(W)!=true)return;
            var next=Profiles.Merge(all,Profiles.ReadFrom(dialog.FileName));
            int count=next.Count-all.Count;
            if(count==0){MessageBox.Show(W,"没有可以新增的机器，已有编号会自动跳过。","导入配置");return;}
            if(MessageBox.Show(W,"即将新增 "+count+" 台机器，保留原有配置。请确认来源可信，并在首次连接前检查地址和私钥路径。","导入配置",MessageBoxButton.OKCancel,MessageBoxImage.Question)!=MessageBoxResult.OK)return;
            int first=all.Count;Profiles.Write(next);all=next;LoadForm(next[first],true);Text("Status").Text="已导入 "+count+" 台";
        });};
        Btn("Min").Click+=delegate{W.WindowState=WindowState.Minimized;};
        Btn("Max").Click+=delegate{W.WindowState=W.WindowState==WindowState.Maximized?WindowState.Normal:WindowState.Maximized;};
        W.StateChanged+=delegate{
            bool full=W.WindowState==WindowState.Maximized;
            Btn("Max").Content=full?"\uE923":"\uE922";Btn("Max").ToolTip=full?"还原":"最大化";
            ((Grid)W.Content).Margin=new Thickness(full?7:0);
        };
        ResizeLayout();
        Advanced.Checked+=delegate{
            Visible("Extra",true);
            W.Dispatcher.BeginInvoke(new Action(delegate{if(Advanced.IsChecked==true)Get<ScrollViewer>("FormScroll").ScrollToEnd();}),System.Windows.Threading.DispatcherPriority.Loaded);
        };
        Advanced.Unchecked+=delegate{Visible("Extra",false);};
        Modes.ItemsSource=new[]{"Linux 远程桌面","仅 SSH 终端","Windows 远程桌面"};
        Modes.SelectionChanged+=delegate{
            if(busy)return;
            var mode=SelectedRoute();
            if(mode==Route.Windows)Box("Port").Text="3389";
            else if(previous==Route.Windows)Box("Port").Clear();
            if(mode==Route.Auto)Box("DesktopPort").Text="5900";
            previous=mode;UpdateMode();Change();
        };
        foreach(string key in new[]{"MachineName","Address","Port","User","DesktopPort","KeyFile","Jump"})Box(key).TextChanged+=delegate{Change();};
        Silent.Checked+=delegate{Change();};Silent.Unchecked+=delegate{Change();};
        Box("Search").TextChanged+=delegate{RefreshList();};
        DataObject.AddPastingHandler(Box("Address"),delegate(object sender,DataObjectPastingEventArgs e){
            if(SelectedRoute()==Route.Windows || !e.DataObject.GetDataPresent(DataFormats.UnicodeText))return;
            string line=((string)e.DataObject.GetData(DataFormats.UnicodeText)).Trim();
            if(!line.StartsWith("ssh ",StringComparison.OrdinalIgnoreCase))return;
            e.CancelCommand();
            Attempt(delegate{
                Machine parsed=Machine.ParseLogin(line);
                Box("Address").Text=parsed.Host;
                Box("Port").Text=parsed.Port==0?"":parsed.Port.ToString();
                Box("User").Text=parsed.User;
                Silent.IsChecked=false;
            });
        });
        Btn("Add").Click+=delegate{if(Discard()){LoadForm(new Machine(),true);Box("MachineName").Focus();}};
        Btn("Copy").Click+=delegate{Attempt(delegate{
            var m=Read();m.Id=Guid.NewGuid().ToString("N");m.Name=m.Name.Substring(0,Math.Min(m.Name.Length,75))+" 副本";m.Silent=false;
            LoadForm(m,true);Change();Box("MachineName").Focus();Box("MachineName").SelectAll();
        });};
        Btn("Browse").Click+=delegate{
            var picker=new OpenFileDialog{Title="选择 SSH 私钥文件",CheckFileExists=true,Filter="所有文件|*.*"};
            if(picker.ShowDialog(W)==true)Box("KeyFile").Text=picker.FileName;
        };
        Btn("Delete").Click+=delegate{Attempt(delegate{
            if(MessageBox.Show(W,"从本机列表移除“"+current.Name+"”？远端机器和密钥文件不受影响。","移除机器",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
            Vault.Delete(current.Id);
            var next=all.Where(m=>m.Id!=current.Id).ToList();Profiles.Write(next);all=next;LoadForm(all.FirstOrDefault()??new Machine(),true);
        });};
        Btn("Save").Click+=delegate{Save(false,false);};
        Btn("Connect").Click+=delegate{Save(true,false);};
        Btn("Terminal").Click+=delegate{Save(true,true);};
        Btn("Reprovision").Click+=delegate{Attempt(delegate{
            var m=SaveProfileOnly();
            RunProvision(m);
        });};
        Btn("ClearCred").Click+=delegate{Attempt(delegate{
            Vault.Delete(current.Id);
            UpdateMode();
            Text("Status").Text="已清除本机保存的 SSH 凭据";
        });};
        Btn("Transfer").Click+=delegate{Attempt(delegate{
            var m=SaveProfileOnly();
            var dlg=new TransferDialog(W,m,delegate(string newDir){
                W.Dispatcher.BeginInvoke(new Action(delegate{
                    m.UploadDir=newDir;
                    var next=new List<Machine>(all);int idx=next.FindIndex(a=>a.Id==m.Id);
                    if(idx>=0){next[idx]=m;Profiles.Write(next);all=next;}
                }));
            },delegate(string newDlDir){
                W.Dispatcher.BeginInvoke(new Action(delegate{
                    m.DownloadDir=newDlDir;
                    var next=new List<Machine>(all);int idx=next.FindIndex(a=>a.Id==m.Id);
                    if(idx>=0){next[idx]=m;Profiles.Write(next);all=next;}
                }));
            });
            dlg.ShowDialog();
        });};
        List.SelectionChanged+=delegate{
            var target=List.SelectedItem as Machine;
            if(busy || target==null || target.Id==current.Id)return;
            if(Discard())LoadForm(target,false);
            else RefreshList();
        };
        List.MouseDoubleClick+=delegate(object s,MouseButtonEventArgs e){
            var row=ItemsControl.ContainerFromElement(List,e.OriginalSource as DependencyObject) as ListBoxItem;
            if(row!=null && row.IsSelected && row.DataContext==current)Save(true,false);
        };
        List.KeyDown+=delegate(object s,KeyEventArgs e){if(e.Key==Key.Enter && List.SelectedItem!=null){Save(true,false);e.Handled=true;}};
        W.PreviewKeyDown+=delegate(object s,KeyEventArgs e){
            if(Keyboard.Modifiers==ModifierKeys.Control){
                if(e.Key==Key.N){Btn("Add").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));e.Handled=true;}
                if(e.Key==Key.S){Save(false,false);e.Handled=true;}
                if(e.Key==Key.Enter){Save(true,false);e.Handled=true;}
                if(e.Key==Key.F){Box("Search").Focus();Box("Search").SelectAll();e.Handled=true;}
            }
        };
        W.Closing+=delegate(object s,System.ComponentModel.CancelEventArgs e){if(!Discard())e.Cancel=true;};
        LoadForm(all.FirstOrDefault()??new Machine(),true);
    }
    void Change(){if(!busy){dirty=true;Text("Status").Text="未保存";}}
    bool Discard(){return !dirty || MessageBox.Show(W,"放弃本次未保存的更改？","切换配置",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)==MessageBoxResult.Yes;}
    void Attempt(Action act){try{act();}catch(Exception ex){MessageBox.Show(W,ex.Message,Brand.Name,MessageBoxButton.OK,MessageBoxImage.Warning);}}
    void RefreshList(){
        bool was=busy;busy=true;
        string key=Value("Search");
        Visible("Placeholder",key=="");
        var shown=all.Where(m=>(m.Name+" "+m.Address+" "+m.Badge).IndexOf(key,StringComparison.OrdinalIgnoreCase)>=0).ToList();
        List.ItemsSource=shown;List.SelectedItem=shown.FirstOrDefault(m=>m.Id==current.Id);
        Text("Count").Text=key==""?"我的机器  "+all.Count:"搜索结果  "+shown.Count;
        Visible("Empty",shown.Count==0);
        Text("Empty").Text=key==""?"点击「添加」创建连接":"没有匹配的机器";
        if(List.SelectedItem!=null)List.ScrollIntoView(List.SelectedItem);
        busy=was;
    }
    void LoadForm(Machine m,bool clear){
        busy=true;current=m;
        bool exists=all.Any(a=>a.Id==m.Id);
        Text("Heading").Text=exists?m.Name:"添加机器";
        Visible("Delete",exists);Visible("Copy",exists);
        if(clear)Box("Search").Clear();
        RefreshList();
        Box("MachineName").Text=m.Name??"";
        Box("Address").Text=m.Host;Box("Port").Text=m.Port==0?"":m.Port.ToString();
        Box("User").Text=m.User;Box("DesktopPort").Text=m.Desktop.ToString();Box("KeyFile").Text=m.Key;Box("Jump").Text=m.Jump;
        Silent.IsChecked=m.Silent;Modes.SelectedIndex=ModeToIndex(m.Mode);previous=SelectedRoute();
        Advanced.IsChecked=false; UpdateMode();Get<ScrollViewer>("FormScroll").ScrollToTop();
        dirty=false;Text("Status").Text="";busy=false;
    }
    void UpdateMode(){
        var route=SelectedRoute();
        bool ssh=route!=Route.Windows,desk=ssh && route!=Route.Terminal;
        Visible("SshFields",ssh);Visible("DesktopGroup",false);Visible("Silent",desk);Visible("Terminal",desk);
        Visible("ReprovisionLine",desk);Visible("Transfer",ssh);
        Visible("UserLine",ssh);Visible("Lock",false);
        Text("Subtitle").Text=route==Route.Auto?"Linux  ·  自适应远程桌面 (SSH 隧道)":(route==Route.Terminal?"SSH  ·  终端":"Windows  ·  RDP");
        Text("ConnectLabel").Text=LaunchLabel();
        Btn("Connect").ToolTip=route==Route.Terminal?"保存并打开 SSH 终端  Ctrl+Enter":"保存并打开远程桌面  Ctrl+Enter";
        Text("AddressLabel").Text="机器地址";
        Advanced.Tag=desk?"私钥、跳板机、静默连接、环境初始化":"私钥、跳板机";
        Box("Address").Tag=ssh?"IP、域名或粘贴 SSH 命令":"IP 地址或域名";
        Box("Address").ToolTip=ssh?"支持 SSH 别名，或粘贴 ssh -p 端口 用户名@主机":"IP 地址或域名";
        Text("PortLabel").Text=ssh?"SSH 端口":"RDP 端口";
        Text("DesktopLabel").Text="桌面端口";
        Box("DesktopPort").IsReadOnly=false;
        bool ready=current!=null && current.Provisioned;
        Visible("ClearCred",desk && current!=null && Vault.Has(current.Id));
        Text("ProvisionState").Text=ready?"已就绪（"+(current.AutoKind=="rdp"?"xrdp ":"VNC ")+"端口 "+current.Desktop+"）":"尚未完成探测（首次保存或点击右侧可自动配置）";
        Text("Help").Text=route==Route.Auto
            ?(ready?"远端环境已就绪，点击上方「打开远程桌面」即可一键连接。":"首次保存时将自动探测远端系统环境，并按需完成增量依赖部署与免密配置。")
            :(route==Route.Terminal?"打开命令行，适用于没有图形桌面的服务器。":"通过内网或 VPN 访问已启用远程桌面的 Windows 电脑。");
        Text("Note").Text=ssh?"支持 IP、域名和 SSH 别名。端口留空沿用配置，通常为 22。首次登录请核对主机指纹。":"登录凭据由 Windows 远程桌面客户端处理。";
    }
    Machine Read(){
        Route mode=SelectedRoute();
        bool ssh=mode!=Route.Windows;
        var m=new Machine{Id=current.Id,Mode=mode,Host=Value("Address"),Name=Value("MachineName"),Port=Machine.ParsePort(Value("Port"),ssh),Provisioned=current.Provisioned,AutoKind=current.AutoKind,UploadDir=current.UploadDir,DownloadDir=current.DownloadDir};
        if(ssh){
            m.User=Value("User");m.Key=Value("KeyFile");m.Jump=Value("Jump");
            int at=m.Host.LastIndexOf('@');
            if(at>0){
                if(m.User!="" && m.User!=m.Host.Substring(0,at))throw new Exception("地址中的用户名与 SSH 用户名不一致。");
                m.User=m.Host.Substring(0,at);m.Host=m.Host.Substring(at+1);
            }
            if(mode==Route.Auto){
                m.Silent=Silent.IsChecked==true;
                m.AutoKind=current.Mode==Route.Xrdp?"rdp":current.AutoKind;
                m.Desktop=current.Desktop>0?current.Desktop:5900;
            }
        }
        if(m.Host.StartsWith("[") && m.Host.EndsWith("]"))m.Host=m.Host.Substring(1,m.Host.Length-2);
        if(m.Name=="")m.Name=m.Host;
        if(!string.Equals(m.Host,current.Host,StringComparison.OrdinalIgnoreCase) || m.User!=current.User){m.Provisioned=false;}
        m.Validate(false);return m;
    }
    Machine SaveProfileOnly(){
        var m=Read();
        if(all.Any(a=>a.Id!=m.Id && string.Equals(m.Name,a.Name,StringComparison.OrdinalIgnoreCase)))throw new Exception("已有同名机器，请换一个名称。");
        if(dirty || !File.Exists(Profiles.FilePath) || !all.Any(a=>a.Id==m.Id)){
            var next=new List<Machine>(all);int i=next.FindIndex(a=>a.Id==m.Id);
            if(i<0)next.Add(m);else next[i]=m;
            Profiles.Write(next);all=next;LoadForm(m,true);
        }
        Text("Status").Text="已保存";
        return m;
    }
    void RunProvision(Machine m,bool autoOpen=false){
        m.Validate(true);
        var res=Provision.ShowDialog(W,m);
        if(res!=null && res.Success){
            m.Provisioned=true;
            m.AutoKind=res.Kind;
            m.Desktop=res.DesktopPort;
            if(res.KeyAuthReady)m.Silent=true;
            var next=new List<Machine>(all);int i=next.FindIndex(a=>a.Id==m.Id);
            if(i>=0)next[i]=m;else next.Add(m);
            Profiles.Write(next);all=next;LoadForm(m,true);
            Text("Status").Text="环境已就绪";
            if(res.OpenAfter || autoOpen){
                Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location,"--session "+m.Id){UseShellExecute=false}).Dispose();
            }
        }
    }
    void Save(bool launch,bool terminal){
        Attempt(delegate{
            bool isNew=!all.Any(a=>a.Id==current.Id);
            var m=SaveProfileOnly();
            if(launch && !terminal && m.Mode==Route.Auto && !m.Provisioned){
                RunProvision(m,true);
                return;
            }
            if(!launch && !terminal && isNew && m.Mode!=Route.Windows && m.Mode!=Route.Terminal && Provision.AutoOnFirstSave){
                RunProvision(m);
                return;
            }
            if(launch){
                m.Validate(true);
                Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location,(terminal?"--shell ":"--session ")+m.Id){UseShellExecute=false}).Dispose();
            }
        });
    }
}
static class Program {
    [STAThread]
    public static void Main(string[] args){
        try{
            if(args.Length==1 && args[0]=="--check-ssh"){
                try { var ssh=SshTools.Current; Console.WriteLine(ssh.Bundled?"bundled":"system"); }
                catch(Exception ex){Console.Error.WriteLine(ex.Message); Environment.ExitCode=1;}
                return;
            }
            string askId=Environment.GetEnvironmentVariable("REBOT_ASKPASS_ID");
            if(!string.IsNullOrEmpty(askId)){
                Profiles.Initialize();
                string prompt=args.Length>0?string.Join(" ",args):"";
                if(prompt.IndexOf("continue connecting",StringComparison.OrdinalIgnoreCase)>=0){Console.Write("yes\n");return;}
                string pwd=Vault.Load(askId);
                if(pwd!=null)Console.Write(pwd+"\n");
                return;
            }
            Profiles.Initialize();
            if(args.Length==1 && args[0]=="--check-storage"){
                var data=Profiles.Load();
                string testPath=Path.Combine(Path.GetDirectoryName(Profiles.FilePath),Guid.NewGuid().ToString("N")+".tmp");
                try{
                    Profiles.WriteTo(testPath,data,false);
                    Profiles.WriteTo(testPath,data,false);
                    if(Profiles.ReadFrom(testPath).Count!=data.Count)Environment.ExitCode=2;
                }finally{if(File.Exists(testPath))File.Delete(testPath);}
                return;
            }
            if(args.Length==2 && args[0]=="--transfer"){
                var list=Profiles.Load();
                var m=list.Single(a=>a.Id==args[1]);
                var app=new Application();
                var dlg=new TransferDialog(null,m,newDir=>{m.UploadDir=newDir;Profiles.Write(list);},newDlDir=>{m.DownloadDir=newDlDir;Profiles.Write(list);});
                app.Run(dlg);
                return;
            }
            if((args.Length==4 || args.Length==5) && args[0]=="--transfer-run"){
                var list=Profiles.Load();
                var m=list.Single(a=>a.Id==args[1]);
                var items=TransferEngine.CollectItems(new[]{args[2]});
                int ch=args.Length==5?int.Parse(args[4]):3;
                var st=TransferEngine.RunOverSsh(m,items,args[3],ch,null,line=>Console.WriteLine(line),CancellationToken.None);
                Console.WriteLine("TRANSFER_OK files="+st.TotalFiles+" skipped="+st.SkippedFiles+" resumed="+st.ResumedFiles+" bytes="+st.TransferredBytes+" elapsed="+st.ElapsedSeconds.ToString("0.00")+" mbps="+st.AvgMBps.ToString("0.00"));
                return;
            }
            if(args.Length==2 && args[0]=="--provision"){
                var list=Profiles.Load();
                var m=list.Single(a=>a.Id==args[1]);
                var app=new Application();
                var dlg=new ProvisionDialog(null,m);
                app.Run(dlg);
                if(dlg.Result!=null && dlg.Result.Success){
                    m.Provisioned=true;m.AutoKind=dlg.Result.Kind;m.Desktop=dlg.Result.DesktopPort;
                    if(dlg.Result.KeyAuthReady)m.Silent=true;
                    Profiles.Write(list);
                    if(dlg.Result.OpenAfter)Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location,"--session "+m.Id){UseShellExecute=false}).Dispose();
                }
                return;
            }
            if(args.Length==2 && (args[0]=="--shell"||args[0]=="--session")){
                var m=Profiles.Load().Single(a=>a.Id==args[1]);
                if(args[0]=="--shell"){m.Mode=Route.Terminal;m.Silent=false;}
                Session.Run(m);return;
            }
            bool first;
            using(var mutex=new Mutex(true,@"Local\ReBotDesktopManager_v3",out first)){
                if(!first){
                    foreach(var p in Process.GetProcessesByName(Process.GetCurrentProcess().ProcessName)){
                        if(p.MainWindowTitle==Brand.Name){ShowWindow(p.MainWindowHandle,9);SetForegroundWindow(p.MainWindowHandle);break;}
                    }
                    return;
                }
                var app=new Application();var manager=new Manager();app.Run(manager.W);
            }
        }catch(Exception e){if(args.Length==1 && args[0]=="--check-storage"){Environment.ExitCode=1;return;} MessageBox.Show(e.GetBaseException().Message,Brand.Name,MessageBoxButton.OK,MessageBoxImage.Error);}
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")]static extern bool ShowWindow(IntPtr handle,int cmd);
    [System.Runtime.InteropServices.DllImport("user32.dll")]static extern bool SetForegroundWindow(IntPtr handle);
}

