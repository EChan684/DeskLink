using System;
using System.Diagnostics;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
static class Checks{
 static int count;
 static void Assert(bool res,string test){
    if(!res)throw new Exception(test); Console.WriteLine("PASS "+test);count++;
 }
 static void Paint(Window w,string file,int width,int height){
    w.Width=width;w.Height=height;
    var visual=(Grid)w.Content;
    visual.Measure(new Size(width,height));visual.Arrange(new Rect(0,0,width,height));visual.UpdateLayout();
    var target=new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);
    target.Render(visual);
    var enc=new PngBitmapEncoder();enc.Frames.Add(BitmapFrame.Create(target));
    using(var stream=File.Create(file+".png"))enc.Save(stream);
 }
 static string Code=System.Reflection.Assembly.GetExecutingAssembly().Location;
 static string here=Path.GetDirectoryName(Code);
 static void MakeIcon(FrameworkElement mark){
    int[] sizes={16,20,24,32,40,48,64,96,128,256};
    var frames=new List<byte[]>();
    foreach(int size in sizes){
        var draw=new DrawingVisual();
        using(var pen=draw.RenderOpen())pen.DrawRectangle(new VisualBrush(mark),null,new Rect(0,0,size,size));
        var pic=new RenderTargetBitmap(size,size,96,96,PixelFormats.Pbgra32);
        pic.Render(draw);
        var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(pic));
        using(var buf=new MemoryStream()){png.Save(buf);frames.Add(buf.ToArray());}
    }
    using(var writer=new BinaryWriter(File.Create("studio.ico"))){
        writer.Write((short)0);writer.Write((short)1);writer.Write((short)sizes.Length);
        int offset=6+16*sizes.Length;
        for(int i=0;i<sizes.Length;i++){
            writer.Write((byte)sizes[i]);writer.Write((byte)sizes[i]);writer.Write((short)0);
            writer.Write((short)1);writer.Write((short)32);
            writer.Write(frames[i].Length);writer.Write(offset);offset+=frames[i].Length;
        }
        foreach(var frame in frames)writer.Write(frame);
    }
 }
 static void Fake(string[] args){
    if(args[0]=="-a"){
        var parts=args[Array.IndexOf(args,"-L")+1].Split(':');
        int port=int.Parse(parts[1]);
        var socket=new TcpListener(IPAddress.Loopback,port);socket.Start();
        if(args.Last().Contains("start_remote_desktop.sh"))Console.WriteLine("VNC_READY\nREBOT_START_OK");
        if(args.Last().Contains("exec x11vnc"))Console.WriteLine("PORT="+parts[3]);
        using(var client=socket.AcceptTcpClient()){
            client.GetStream().WriteByte(101);Thread.Sleep(12000);
        }
    }else{
        int port=int.Parse(args[0].Split(':').Last());
        using(var client=new TcpClient("127.0.0.1",port)){
            if(client.GetStream().ReadByte()!=101)throw new Exception("Bad stream");
            File.WriteAllText(Path.Combine(here,"ok"+port+".log"),args[0]);Thread.Sleep(900);
        }
    }
 }
 [STAThread]public static int Main(string[] args){
 try{
    if(args.Length>0){Fake(args);return 0;}
    Directory.SetCurrentDirectory(here);
    Profiles.FilePath=Path.Combine(here,"test"+Guid.NewGuid().ToString("N")+".xml");
    var seed=Profiles.Load().Single();
    Profiles.WriteTo(Path.Combine(here,"我的机器.xml"),new List<Machine>{seed},false);
    var read=Profiles.ReadFrom(Path.Combine(here,"我的机器.xml"));
    var imported=Profiles.Merge(new List<Machine>(),read);
    Assert(imported.Count==1 && !imported[0].Silent && imported[0].Host==seed.Host,"export import and interactive first login");
    Assert(Profiles.Merge(imported,read).Count==1,"skip duplicates");
    Assert(Profiles.Merge(imported,new List<Machine>{Machine.Training()})[1].Name!=seed.Name,"preserve same name");
    Assert(seed.Host=="gpu.example.com"&&seed.Mode==Route.Legacy && seed.User=="demo"&&seed.Silent,"original profile");
    var other=new Machine{Name="cloud",Host="gpu.test",User="test",Port=3022,Desktop=5901,Mode=Route.Vnc,Key=@"D:\cloud key\gpu.pem",Jump="jump@proxy.test:2222"};
    other.Validate(false);
    var a=Session.Arguments(other,55000);
    Assert(a.Contains("127.0.0.1:55000:127.0.0.1:5901") && a.Contains(other.Key) && a.Contains(other.Jump) && !a.Any(s=>s.Contains("start_remote")) && a.Contains("-N"),"separate SSH args");
    foreach(string host in new[]{"a ; b","-V","-oProxyCommand=other","etc/foo","@","bad\nline","host:3322","user@host"}){
        var bad=other.Copy();bad.Host=host;bool caught=false;try{bad.Validate(false);}catch{caught=true;}Assert(caught,"reject invalid host");
    }
    var fail=other.Copy();fail.Jump="-oProxyCommand=x";try{fail.Validate(false);return 4;}catch{Assert(true,"reject invalid jump");}
    Assert(Session.Arguments(seed,53001).Last().Contains("~/start_remote_desktop.sh"),"training script");
    var x11Args=Session.Arguments(new Machine{Name="x11",Host="gpu.test",User="u",Mode=Route.X11,Desktop=5901},53002).Last();
    Assert(x11Args.Contains("Xephyr") && x11Args.Contains("xrandr -s 1920x1080") && x11Args.Contains("REBOT_NO_MONITOR") && x11Args.Contains("-xrandr resize"),"X11 auto virtual display and black screen guard");
    var win=new Machine{Mode=Route.Windows,Host="2001:db8::a",Port=3389};win.Name="Test";win.Validate(false);
    Assert(win.RdpAddress()=="[2001:db8::a]:3389","IPv6 RDP");
    var parsed=Machine.ParseLogin("ssh -p 20388 root@dev.example.test");
    Assert(parsed.Host=="dev.example.test" && parsed.Port==20388 && parsed.User=="root","paste SSH login");
    bool rejected=false;try{Machine.ParseLogin("ssh -p 22 test@test.example.test echo hello");}catch{rejected=true;}
    Assert(rejected,"reject pasted commands");
    Provision.AutoOnFirstSave=false;
    var pLegacy=Provision.Analyze("PKG_MGR=apt\nHAS_LEGACY=1\nVNC_PORT=0\nHAS_XRDP=0\nHAS_X11VNC=1\nHAS_XEPHYR=1\nHAS_TIGERVNC=0\nDESKTOP=gnome-shell\nHAS_XAUTH=1\nMONITORS=0\n");
    Assert(!pLegacy.NeedsInstall && pLegacy.Kind=="vnc" && pLegacy.DesktopPort==5900,"provision detect legacy");
    var pVnc=Provision.Analyze("PKG_MGR=apt\nHAS_LEGACY=0\nVNC_PORT=5901\nHAS_XRDP=0\n");
    Assert(!pVnc.NeedsInstall && pVnc.Kind=="vnc" && pVnc.DesktopPort==5901,"provision detect existing vnc");
    var pXrdp=Provision.Analyze("PKG_MGR=apt\nHAS_LEGACY=0\nVNC_PORT=0\nHAS_XRDP=1\n");
    Assert(!pXrdp.NeedsInstall && pXrdp.Kind=="rdp" && pXrdp.DesktopPort==3389,"provision detect xrdp");
    var pX11=Provision.Analyze("PKG_MGR=apt\nHAS_LEGACY=0\nVNC_PORT=0\nHAS_XRDP=0\nHAS_X11VNC=1\nHAS_XEPHYR=1\nHAS_TIGERVNC=0\nDESKTOP=gnome-shell\nHAS_XAUTH=1\nMONITORS=0\n");
    Assert(!pX11.NeedsInstall && pX11.Kind=="vnc" && pX11.DesktopPort==5900,"provision detect x11vnc + Xephyr");
    var pBare=Provision.Analyze("PKG_MGR=apt\nHAS_LEGACY=0\nVNC_PORT=0\nHAS_XRDP=0\nHAS_X11VNC=0\nHAS_XEPHYR=0\nHAS_TIGERVNC=0\nDESKTOP=\nHAS_XAUTH=0\nMONITORS=-1\n");
    Assert(pBare.NeedsInstall && pBare.Kind=="vnc" && pBare.DesktopPort==5901 && pBare.InstallPackages.Contains("tigervnc-standalone-server") && pBare.InstallPackages.Contains("xfce4"),"provision plan bare server install");
    var pCloudPre=Provision.Analyze("PKG_MGR=apt\nHAS_LEGACY=0\nVNC_PORT=0\nHAS_XRDP=0\nHAS_X11VNC=0\nHAS_XEPHYR=1\nHAS_TIGERVNC=0\nDESKTOP=gnome-shell\nHAS_XAUTH=0\nMONITORS=-1\n");
    Assert(pCloudPre.NeedsInstall && pCloudPre.Kind=="vnc" && pCloudPre.DesktopPort==5901 && pCloudPre.InstallPackages=="tigervnc-standalone-server dbus-x11","provision plan cloud preinstalled desktop minimal");
    var setupSh=Provision.BuildInteractiveSetupScript(pBare);
    Assert(Provision.ProbeScript.Contains("port_open") && Provision.AutoStartScript.Contains("Xtigervnc") && Provision.AutoStartScript.Contains("pick_tvnc_desktop") && setupSh.Contains("id -u") && setupSh.Contains("authorized_keys") && setupSh.Contains("--no-install-recommends"),"cloud root/container hardening");
    Assert(Provision.AutoStartScript.Contains("fix_close_range.so") && Provision.AutoStartScript.Contains("ENOSYS") && Provision.AutoStartScript.Contains("SYS_close_range") && Provision.AutoStartScript.Contains("xfwm4") && Provision.AutoStartScript.Contains("-BlacklistTimeout=0"),"container close_range seccomp fix and desktop health check");
    Assert(setupSh.Contains("chmod 1777 /tmp") && setupSh.Contains("mirrors.aliyun.com/debian/"),"container /tmp permissions and debian/ubuntu mirror fallback");
    Assert(!Provision.BuildSshBaseArgs(seed,true).Contains(seed.Host),"BuildSshBaseArgs omits host");
    int setupCmdLen=Provision.GzipBase64(setupSh).Length;
    Assert(setupCmdLen<20000,"compressed setup cmd fits CreateProcessW limit ("+setupCmdLen+")");
    Assert(!setupSh.Contains("缺啥补啥") && !setupSh.Contains("方案 A"),"academic wording only");
    string geom=Session.TargetGeometry();
    var gParts=geom.Split('x');
    int gw=int.Parse(gParts[0]),gh=int.Parse(gParts[1]);
    Assert(gw>=1280 && gh>=720 && gw%8==0 && gh%8==0,"adaptive target geometry "+geom);
    string testCredId="00000000000000000000000000000001";
    Vault.Save(testCredId,"S3cret!Test#2026");
    Assert(Vault.Has(testCredId) && Vault.Load(testCredId)=="S3cret!Test#2026","DPAPI vault round-trip");
    Vault.Delete(testCredId);
    Assert(!Vault.Has(testCredId),"DPAPI vault delete");
    var autoVnc=Session.Arguments(new Machine{Name="auto",Host="gpu.test",User="u",Mode=Route.Auto,AutoKind="vnc",Desktop=5900},53003).Last();
    Assert(autoVnc.Contains("auto_start.sh") && autoVnc.Contains("REBOT_NOT_PROVISIONED"),"auto mode vnc args");
    var autoRdp=Session.Arguments(new Machine{Name="auto",Host="gpu.test",User="u",Mode=Route.Auto,AutoKind="rdp",Desktop=3389},53004);
    Assert(autoRdp.Contains("-N") && autoRdp.Contains("127.0.0.1:53004:127.0.0.1:3389"),"auto mode rdp args");
    foreach(Route route in new[]{Route.Auto,Route.Vnc,Route.Legacy,Route.Terminal,Route.Xrdp,Route.X11}){
        var host=seed.Copy();host.Mode=route;host.Host="localhost";host.User="sample";
        if(route==Route.Vnc)host.Jump="jump@proxy.test:2222";
        var gen=Session.Arguments(host,58003);
        var info=new ProcessStartInfo(Session.Ssh,"-G -F none "+string.Join(" ",gen.Select(s=>"\""+s.Replace("\"","\\\"")+"\""))){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
        using(var child=Process.Start(info)){
            string output=child.StandardOutput.ReadToEnd();string error=child.StandardError.ReadToEnd();
            child.WaitForExit();
            if(child.ExitCode!=0)throw new Exception(error);
            Assert(output.Contains("user sample") && output.Contains("hostname localhost") && (route==Route.Terminal || output.Contains("58003")),"OpenSSH dry run "+route);
        }
    }
    var app=new Application();var man=new Manager();var w=man.W;
    Func<string,TextBox> box=k=>(TextBox)w.FindName(k);
    Action<string> click=k=>((Button)w.FindName(k)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    Paint(w,"first",1060,752);
    MakeIcon((FrameworkElement)w.FindName("AppMark"));
    var advanced=(System.Windows.Controls.Primitives.ToggleButton)w.FindName("Advanced");
    Assert(w.FindName("BigText")==null,"large text mode removed");
    Assert(w.FindName("Transfer")!=null && ((UIElement)w.FindName("Transfer")).Visibility==Visibility.Visible,"transfer button visible on Linux");
    Assert(((TextBlock)w.FindName("ConnectLabel")).Text=="打开远程桌面","standalone desktop launch label");
    Assert(VisualTreeHelper.GetParent((DependencyObject)w.FindName("Connect"))!=VisualTreeHelper.GetParent((DependencyObject)w.FindName("Save")),"launch button separated from save");
    Assert(((StackPanel)w.FindName("Extra")).Visibility==Visibility.Collapsed,"advanced collapsed");
    advanced.IsChecked=true;
    Paint(w,"advanced",1060,974);
    Assert(((StackPanel)w.FindName("Extra")).Visibility==Visibility.Visible && ((CheckBox)w.FindName("Silent")).IsChecked==true,"advanced visible and retains silent mode");
    advanced.IsChecked=false;
    click("Add");Paint(w,"newsmall",822,585);
    Assert(((TextBlock)w.FindName("Heading")).Text=="添加机器" && box("Address").Text=="","new form");
    Paint(w,"new",1060,752);
    w.ShowInTaskbar=false;w.ShowActivated=false;w.WindowStartupLocation=WindowStartupLocation.Manual;w.Left=-8000;w.Top=-8000;w.Show();
    var menu=(ComboBox)w.FindName("Mode");
    Assert(System.Windows.Shell.WindowChrome.GetWindowChrome(w)!=null && System.Windows.Shell.WindowChrome.GetIsHitTestVisibleInChrome((Button)w.FindName("Exit")),"caption controls accessible");
    menu.IsDropDownOpen=true;w.UpdateLayout();
    var popup=(System.Windows.Controls.Primitives.Popup)menu.Template.FindName("PART_Popup",menu);
    var panel=(FrameworkElement)popup.Child;panel.UpdateLayout();
    var bitmap=new RenderTargetBitmap((int)panel.ActualWidth+1,(int)panel.ActualHeight+1,96,96,PixelFormats.Pbgra32);
    bitmap.Render(panel);
    var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bitmap));
    using(var f=File.Create("list.png"))png.Save(f);
    Assert(menu.Items.Count==3,"three streamlined modes");
    Assert(panel.ActualHeight>90,"dropdown visible");menu.IsDropDownOpen=false;w.Hide();
    var modes=(ComboBox)w.FindName("Mode");
    Assert(modes.SelectedIndex==0,"legacy profile maps to Linux auto mode");
    click("Add");box("MachineName").Text="云端训练机";modes.SelectedIndex=0;box("Address").Text="dev@gpu.test";box("Port").Text="2222";box("Jump").Text="jump@bastion.test";click("Save");
    var loaded=Profiles.Load();Assert(loaded.Count==2&&loaded[1].Mode==Route.Auto&&loaded[1].User=="dev"&&loaded[1].Host=="gpu.test","add and persist form");
    box("MachineName").Text="云端节点 A";click("Save");Assert(Profiles.Load().Count==2&&File.Exists(Profiles.FilePath+".bak"),"edit atomic backup");
    var list=(ListBox)w.FindName("Hosts");
    box("Search").Text="demo";Assert(list.Items.Count==1,"search");box("Search").Text="zzzzzzmissing";Assert(((TextBlock)w.FindName("Empty")).Visibility==Visibility.Visible,"empty results");box("Search").Clear();
    list.SelectedIndex=0;Assert(box("Address").Text==seed.Host,"switch profile");
    click("Copy");Assert(box("MachineName").Text.Contains("副本") && ((CheckBox)w.FindName("Silent")).IsChecked==false,"copy");
    for(int i=0;i<3;i++){
      modes.SelectedIndex=i;
      Assert(((FrameworkElement)w.FindName("DesktopGroup")).Visibility==Visibility.Collapsed,"mode "+i+" hides desktop port");
      Assert(((FrameworkElement)w.FindName("Transfer")).Visibility==(i==2?Visibility.Collapsed:Visibility.Visible),"transfer visibility mode "+i);
    }
    modes.SelectedIndex=1;
    Assert(((TextBlock)w.FindName("ConnectLabel")).Text=="打开 SSH 终端","terminal launch label");
    Paint(w,"terminal",805,555);
    var pd=new ProvisionDialog(null,seed);
    pd.SetStepForPreview(0,"已完成","SSH 连接成功",35,"尝试静默探测 SSH：demo@gpu.example.com");
    pd.SetStepForPreview(1,"已完成","检测到已有训练机启动脚本，无需安装系统软件包。",60,"检测到已有训练机启动脚本，无需安装系统软件包。");
    pd.SetStepForPreview(2,"已完成","已部署 ~/.config/rebot-remote-desktop/auto_start.sh",90,"自检通过：无需安装系统软件包。");
    pd.SetStepForPreview(3,"已完成","环境已就绪（VNC 端口 5900）",100,"");
    var pRoot=(FrameworkElement)pd.Content;
    pRoot.Measure(new Size(540,double.PositiveInfinity));pRoot.Arrange(new Rect(0,0,540,pRoot.DesiredSize.Height));pRoot.UpdateLayout();
    var pBmp=new RenderTargetBitmap(540,(int)Math.Ceiling(pRoot.DesiredSize.Height),96,96,PixelFormats.Pbgra32);
    pBmp.Render(pRoot);
    var pEnc=new PngBitmapEncoder();pEnc.Frames.Add(BitmapFrame.Create(pBmp));
    using(var f=File.Create("provision.png"))pEnc.Save(f);
    pd.Close();
    var pwdDlg=new PasswordDialog(null,seed,null);
    var pwRoot=(FrameworkElement)pwdDlg.Content;
    pwRoot.Measure(new Size(440,double.PositiveInfinity));pwRoot.Arrange(new Rect(0,0,440,pwRoot.DesiredSize.Height));pwRoot.UpdateLayout();
    var pwBmp=new RenderTargetBitmap(440,(int)Math.Ceiling(pwRoot.DesiredSize.Height),96,96,PixelFormats.Pbgra32);
    pwBmp.Render(pwRoot);
    var pwEnc=new PngBitmapEncoder();pwEnc.Frames.Add(BitmapFrame.Create(pwBmp));
    using(var f=File.Create("password.png"))pwEnc.Save(f);
    pwdDlg.Close();
    var td=new TransferDialog(null,seed,null);
    td.SetPreviewState("已选 12 个视频文件，总计 8.42 GB（来源 1 项）",64.5,"64.5%  ·  92.4 MB/s  ·  5.43 GB / 8.42 GB  ·  预计剩余 33 秒","正在传输…  videos/episode_008.mp4（7/12 个文件）","远端目标目录：/home/demo/transbox（可用空间 420.5 GB）\r\n远端接收端已就绪，正在建立 3 条 SSH 并发通道…\r\n[续传] videos/episode_008.mp4（已完成 12/45 块）");
    var tRoot=(FrameworkElement)td.Content;
    tRoot.Measure(new Size(620,double.PositiveInfinity));tRoot.Arrange(new Rect(0,0,620,tRoot.DesiredSize.Height));tRoot.UpdateLayout();
    var tBmp=new RenderTargetBitmap(620,(int)Math.Ceiling(tRoot.DesiredSize.Height),96,96,PixelFormats.Pbgra32);
    tBmp.Render(tRoot);
    var tEnc=new PngBitmapEncoder();tEnc.Frames.Add(BitmapFrame.Create(tBmp));
    using(var f=File.Create("transfer.png"))tEnc.Save(f);
    td.Close();
    // Loopback test of recv.py: multi-chunk transfer, resume, instant skip, path traversal guard
    string recvPy=Path.Combine(here,"test_recv.py");
    string recvDst=Path.Combine(here,"recv_dst_"+Guid.NewGuid().ToString("N"));
    string srcFile=Path.Combine(here,"sample_10m.bin");
    File.WriteAllText(recvPy,Transfer.ReceiverScript,new System.Text.UTF8Encoding(false));
    byte[] raw10=new byte[10*1024*1024];
    new Random(42).NextBytes(raw10);
    File.WriteAllBytes(srcFile,raw10);
    string srcHash;
    using(var sha=System.Security.Cryptography.SHA256.Create())srcHash=BitConverter.ToString(sha.ComputeHash(raw10)).Replace("-","").ToLowerInvariant();
    string tok=Guid.NewGuid().ToString("N");
    var pySi=new ProcessStartInfo("python", "\""+recvPy+"\" --port 0 --token "+tok){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
    var itemsBase=TransferEngine.CollectItems(new[]{srcFile});
    using(var py=Process.Start(pySi)){
      string line=py.StandardOutput.ReadLine();
      int rPort=int.Parse(line.Split(':')[1].Trim());
      int chunk2m=2*1024*1024;
      // 1) Multi-chunk 3-channel transfer
      var st1=TransferEngine.RunDirect(new[]{rPort,rPort,rPort},tok,itemsBase,recvDst,chunk2m,null,delegate{},CancellationToken.None);
      string dstFile=Path.Combine(recvDst,"sample_10m.bin");
      string dstHash;
      using(var sha=System.Security.Cryptography.SHA256.Create())dstHash=BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(dstFile))).Replace("-","").ToLowerInvariant();
      Assert(st1.TransferredBytes==raw10.Length && dstHash==srcHash,"loopback 3-channel chunked transfer sha256");
      // 2) Restart recv for instant skip test
      py.WaitForExit(3000);
    }
    using(var py=Process.Start(pySi)){
      int rPort=int.Parse(py.StandardOutput.ReadLine().Split(':')[1].Trim());
      var stSkip=TransferEngine.RunDirect(new[]{rPort},tok,itemsBase,recvDst,2*1024*1024,null,delegate{},CancellationToken.None);
      Assert(stSkip.SkippedFiles==1 && stSkip.TransferredBytes==0,"loopback instant skip");
      py.WaitForExit(3000);
    }
    // 3) Simulate 60% interrupted upload and verify true block-level resume
    string dstFile2=Path.Combine(recvDst,"sample_10m.bin");
    File.Delete(dstFile2);
    using(var fs=File.Create(dstFile2+".rebot.part")){fs.Write(raw10,0,6*1024*1024);fs.SetLength(raw10.Length);}
    File.WriteAllText(dstFile2+".rebot.meta","{\"size\":"+raw10.Length+",\"mtime\":"+itemsBase[0].MtimeUnix+",\"chunk\":"+(2*1024*1024)+",\"chunks\":5}");
    File.WriteAllText(dstFile2+".rebot.chunks","0\n1\n2\n");
    using(var py=Process.Start(pySi)){
      int rPort=int.Parse(py.StandardOutput.ReadLine().Split(':')[1].Trim());
      var itemsR=TransferEngine.CollectItems(new[]{srcFile});
      var stRes=TransferEngine.RunDirect(new[]{rPort,rPort},tok,itemsR,recvDst,2*1024*1024,null,delegate{},CancellationToken.None);
      string dstHash;
      using(var sha=System.Security.Cryptography.SHA256.Create())dstHash=BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(dstFile2))).Replace("-","").ToLowerInvariant();
      Assert(stRes.ResumedFiles==1 && stRes.TransferredBytes==4*1024*1024 && dstHash==srcHash,"loopback block-level resume");
      py.WaitForExit(3000);
    }
    // 4) Verify path traversal rejected (upload & download)
    using(var py=Process.Start(pySi)){
      int rPort=int.Parse(py.StandardOutput.ReadLine().Split(':')[1].Trim());
      using(var c=new TransferClient(rPort,tok)){
        var bad=c.InitFile(recvDst,new TransferItem{RelPath="../escape.bin",Size=10,MtimeUnix=1},1024);
        Assert(!(bool)bad["ok"],"loopback reject path traversal");
        var badDl=c.GetChunk(recvDst,"../escape.bin",0,1,out raw10,out srcHash);
        Assert(!(bool)badDl["ok"],"loopback download reject path traversal");
        c.Quit();
      }
      py.WaitForExit(3000);
    }
    // 4b) Loopback 3-channel SSH download: sha256, instant skip, block-level resume
    string dlSrcDir=Path.Combine(here,"dl_src_"+Guid.NewGuid().ToString("N"));
    string dlDstDir=Path.Combine(here,"dl_dst_"+Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dlSrcDir);Directory.CreateDirectory(dlDstDir);
    string dlSub=Path.Combine(dlSrcDir,"云端数据");
    Directory.CreateDirectory(dlSub);
    string dlSrcFile=Path.Combine(dlSub,"sample_dl.bin");
    byte[] rawDl=new byte[10*1024*1024];new Random(99).NextBytes(rawDl);
    File.WriteAllBytes(dlSrcFile,rawDl);
    string dlSrcHash;
    using(var sha=System.Security.Cryptography.SHA256.Create())dlSrcHash=BitConverter.ToString(sha.ComputeHash(rawDl)).Replace("-","").ToLowerInvariant();
    using(var py=Process.Start(pySi)){
      int rPort=int.Parse(py.StandardOutput.ReadLine().Split(':')[1].Trim());
      var stDl1=TransferEngine.RunDownloadDirect(new[]{rPort,rPort,rPort},tok,dlSub,dlDstDir,2*1024*1024,null,delegate{},CancellationToken.None);
      string gotFile=Path.Combine(dlDstDir,"云端数据","sample_dl.bin");
      string gotHash;
      using(var sha=System.Security.Cryptography.SHA256.Create())gotHash=BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(gotFile))).Replace("-","").ToLowerInvariant();
      Assert(stDl1.TransferredBytes==rawDl.Length && gotHash==dlSrcHash,"loopback 3-channel download sha256");
      py.WaitForExit(3000);
    }
    using(var py=Process.Start(pySi)){
      int rPort=int.Parse(py.StandardOutput.ReadLine().Split(':')[1].Trim());
      var stDlSkip=TransferEngine.RunDownloadDirect(new[]{rPort},tok,dlSub,dlDstDir,2*1024*1024,null,delegate{},CancellationToken.None);
      Assert(stDlSkip.SkippedFiles==1 && stDlSkip.TransferredBytes==0,"loopback download instant skip");
      py.WaitForExit(3000);
    }
    string dlGotFile=Path.Combine(dlDstDir,"云端数据","sample_dl.bin");
    long dlMtime=(long)(new FileInfo(dlGotFile).LastWriteTimeUtc-new DateTime(1970,1,1,0,0,0,DateTimeKind.Utc)).TotalSeconds;
    File.Delete(dlGotFile);
    using(var fs=File.Create(dlGotFile+".rebot.part")){fs.Write(rawDl,0,6*1024*1024);fs.SetLength(rawDl.Length);}
    File.WriteAllText(dlGotFile+".rebot.meta","{\"size\":"+rawDl.Length+",\"mtime\":"+dlMtime+",\"chunk\":"+(2*1024*1024)+",\"chunks\":5}");
    File.WriteAllText(dlGotFile+".rebot.chunks","0\n1\n2\n");
    using(var py=Process.Start(pySi)){
      int rPort=int.Parse(py.StandardOutput.ReadLine().Split(':')[1].Trim());
      var stDlRes=TransferEngine.RunDownloadDirect(new[]{rPort,rPort},tok,dlSub,dlDstDir,2*1024*1024,null,delegate{},CancellationToken.None);
      string gotHash;
      using(var sha=System.Security.Cryptography.SHA256.Create())gotHash=BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(dlGotFile))).Replace("-","").ToLowerInvariant();
      Assert(stDlRes.ResumedFiles==1 && stDlRes.TransferredBytes==4*1024*1024 && gotHash==dlSrcHash,"loopback download block-level resume");
      py.WaitForExit(3000);
    }
    Directory.Delete(dlSrcDir,true);Directory.Delete(dlDstDir,true);
    File.Delete(recvPy);File.Delete(srcFile);Directory.Delete(recvDst,true);
    // 5) Verify native pure-ASCII askpass.exe helper works end-to-end with zero codepage issues
    string dummyId="askpass_test_"+Guid.NewGuid().ToString("N");
    string dummyPwd="TestSecret!123";
    Vault.Save(dummyId,dummyPwd);
    try{
      var askSi=new ProcessStartInfo("ssh.exe"){UseShellExecute=false};
      Vault.AttachAskPass(askSi,dummyId);
      string launcher=askSi.EnvironmentVariables["SSH_ASKPASS"];
      string dirB64=askSi.EnvironmentVariables["REBOT_VAULT_DIR_B64"];
      Assert(launcher.All(c=>c<=127) && launcher.EndsWith(".exe") && File.Exists(launcher),"AttachAskPass extracts ascii askpass.exe");
      Assert(askSi.EnvironmentVariables["REBOT_ASKPASS_ID"]==dummyId && askSi.EnvironmentVariables["SSH_ASKPASS_REQUIRE"]=="force","AttachAskPass sets required env vars");
      Assert(dirB64.All(c=>c<=127) && System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(dirB64))==Path.Combine(Path.GetDirectoryName(Profiles.FilePath),"vault"),"AttachAskPass base64-encodes vault dir");
      var hpSi=new ProcessStartInfo(launcher,"\"Are you sure you want to continue connecting (yes/no)?\""){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,StandardOutputEncoding=System.Text.Encoding.UTF8};
      hpSi.EnvironmentVariables["REBOT_ASKPASS_ID"]=dummyId;hpSi.EnvironmentVariables["REBOT_VAULT_DIR_B64"]=dirB64;
      using(var p=Process.Start(hpSi)){string o=p.StandardOutput.ReadToEnd();p.WaitForExit(5000);Assert(p.ExitCode==0 && o=="yes\n","askpass.exe answers host key prompt");}
      var pwSi=new ProcessStartInfo(launcher,"\"root@host's password:\""){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,StandardOutputEncoding=System.Text.Encoding.UTF8};
      pwSi.EnvironmentVariables["REBOT_ASKPASS_ID"]=dummyId;pwSi.EnvironmentVariables["REBOT_VAULT_DIR_B64"]=dirB64;
      using(var p=Process.Start(pwSi)){string o=p.StandardOutput.ReadToEnd();p.WaitForExit(5000);Assert(p.ExitCode==0 && o==dummyPwd+"\n","askpass.exe decrypts DPAPI password with LF");}
    }finally{Vault.Delete(dummyId);}
    // 6) Verify Step 3 sub-progress parsing and render ProvisionDialog preview
    double pNext; string pTxt; bool pHide;
    Assert(Provision.ParseStep3Progress("REBOT_STEP3_PCT:20:正在更新软件源索引",0,out pNext,out pTxt,out pHide) && pNext==20 && pHide && pTxt=="正在更新软件源索引","step3 marker parsed and hidden from log");
    Assert(Provision.ParseStep3Progress("Get:1 http://sg.archive.ubuntu.com/ubuntu noble/universe tigervnc-standalone-server",20,out pNext,out pTxt,out pHide) && pNext>=35 && !pHide,"step3 apt Get advances progress");
    Assert(Provision.ParseStep3Progress("Fetched 1,800 kB in 10s (180 kB/s)",50,out pNext,out pTxt,out pHide) && pNext>=70 && !pHide,"step3 apt Fetched advances progress");
    Assert(Provision.ParseStep3Progress("Unpacking tigervnc-standalone-server (1.13.1) ...",70,out pNext,out pTxt,out pHide) && pNext>=72 && !pHide,"step3 dpkg Unpacking advances progress");
    Assert(Provision.ParseStep3Progress("Setting up tigervnc-standalone-server (1.13.1) ...",78,out pNext,out pTxt,out pHide) && pNext>=85 && !pHide,"step3 dpkg Setting up advances progress");
    var pvDlg=new ProvisionDialog(null,seed);
    pvDlg.SetStepForPreview(0,"已完成","SSH 凭据验证成功",38,"尝试建立 SSH 连接："+seed.Address);
    pvDlg.SetStepForPreview(1,"已完成","检测到预装桌面 (gnome-shell)，仅需补齐 VNC 服务组件：tigervnc-standalone-server dbus-x11",58,"[安装] 需要补齐组件：tigervnc-standalone-server dbus-x11");
    pvDlg.SetStepForPreview(2,"进行中","正在下载依赖包…",62,"Get:1 http://sg.archive.ubuntu.com/ubuntu noble/universe amd64 tigervnc-standalone-server");
    pvDlg.SetStep3ProgressForPreview(62,"正在下载依赖包…");
    var pvVisual=(FrameworkElement)pvDlg.Content;
    pvVisual.Measure(new Size(540,double.PositiveInfinity));
    double pvH=Math.Ceiling(pvVisual.DesiredSize.Height);
    pvVisual.Arrange(new Rect(0,0,540,pvH));
    pvVisual.UpdateLayout();
    var pvBg=new DrawingVisual();
    using(var dc=pvBg.RenderOpen()){
        dc.DrawRectangle(pvDlg.Background,null,new Rect(0,0,540,pvH));
        dc.DrawRectangle(new VisualBrush(pvVisual),null,new Rect(0,0,540,pvH));
    }
    var pvBmp=new RenderTargetBitmap(540,(int)pvH,96,96,PixelFormats.Pbgra32);
    pvBmp.Render(pvBg);
    var pvEnc=new PngBitmapEncoder();pvEnc.Frames.Add(BitmapFrame.Create(pvBmp));
    using(var fs=File.Create("provision_step3.png"))pvEnc.Save(fs);
    Assert(File.Exists("provision_step3.png"),"provision step3 preview rendered");
    // 7) Verify unified DeskLink branding, clean viewer args, and DesktopBar preview
    Assert(Brand.LoadWindowIcon()!=null,"DeskLink window icon embedded");
    var vArgsCheck=Session.BuildViewerArgs(55000);
    Assert(vArgsCheck.Contains("127.0.0.1::55000") && vArgsCheck.Contains("-scale=auto") && vArgsCheck.Contains("-showcontrols=no") && vArgsCheck.Contains("-warnfullscr=no"),"viewer hides legacy toolbar and auto-scales");
    var barDlg=new DesktopBar(new Machine{Name="AutoDL云主机",Host="gpu.example.com"});
    var barVisual=(FrameworkElement)barDlg.Content;
    barVisual.Measure(new Size(800,100));
    double bw=Math.Ceiling(barVisual.DesiredSize.Width),bh=Math.Ceiling(barVisual.DesiredSize.Height);
    barVisual.Arrange(new Rect(0,0,bw,bh));
    barVisual.UpdateLayout();
    var barBg=new DrawingVisual();
    using(var dc=barBg.RenderOpen()){
        dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x16,0x73,0x94)),null,new Rect(0,0,bw,bh));
        dc.DrawRectangle(new VisualBrush(barVisual),null,new Rect(0,0,bw,bh));
    }
    var barBmp=new RenderTargetBitmap((int)bw,(int)bh,96,96,PixelFormats.Pbgra32);
    barBmp.Render(barBg);
    var barEnc=new PngBitmapEncoder();barEnc.Frames.Add(BitmapFrame.Create(barBmp));
    using(var fs=File.Create("desktopbar.png"))barEnc.Save(fs);
    Assert(File.Exists("desktopbar.png"),"DeskLink floating control bar rendered");
    // 8) Verify HyCloud helper utilities, uncompressed UTF-8 TAR round-trip, and dual-tab TransferDialog UI
    Assert(HyCloud.IsHyCloudHost("example.gpushare.com") && !HyCloud.IsHyCloudHost("gpu.example.com"),"HyCloud host detection");
    Assert(HyCloud.IsSupportedArchive("dataset.zip") && HyCloud.IsSupportedArchive("data.tar.gz") && !HyCloud.IsSupportedArchive("video.mp4"),"HyCloud archive detection");
    double ossPct;
    Assert(HyCloud.TryParseOssPercent("Total 45.6% done",out ossPct) && Math.Abs(ossPct-45.6)<0.01,"HyCloud progress parser");
    string tmpOssCfg=Path.Combine(here,"oss_cfg_"+Guid.NewGuid().ToString("N")+".ini");
    File.WriteAllText(tmpOssCfg,"endpoint=https://example.invalid\r\ndefaultParallels=5\r\nhyCloudUsername=10000000000\r\nhyCloudToken=old_tok_123\r\n",new System.Text.UTF8Encoding(false));
    Assert(HyCloud.ReadOssConfigUsername(tmpOssCfg)=="10000000000","HyCloud reads saved OSS username");
    HyCloud.ClearOssConfigIdentity(tmpOssCfg);
    string cleanedCfg=File.ReadAllText(tmpOssCfg,System.Text.Encoding.UTF8);
    Assert(cleanedCfg.Contains("endpoint=https://example.invalid\r\n") && cleanedCfg.Contains("defaultParallels=5\r\n") && cleanedCfg.Contains("hyCloudUsername=\r\n") && cleanedCfg.Contains("hyCloudToken=\r\n") && !cleanedCfg.Contains("10000000000") && !cleanedCfg.Contains("old_tok_123"),"HyCloud clears OSS identity preserving config");
    File.Delete(tmpOssCfg);
    Assert(HyCloud.RemotePullPy.Contains("clear_oss_identity()") && HyCloud.RemotePushPy.Contains("clear_oss_identity()"),"HyCloud remote scripts clear stale OSS identity");
    double ioPct, ioMbps, ioEta; long ioDone, ioTotal;
    Assert(HyCloud.TryParseIoStat("[PULL_STAT] 45.25|47448064|104857600|38.40|1.5","PULL",out ioPct,out ioDone,out ioTotal,out ioMbps,out ioEta) && Math.Abs(ioPct-45.25)<0.01 && ioDone==47448064 && ioTotal==104857600 && Math.Abs(ioMbps-38.4)<0.01 && Math.Abs(ioEta-1.5)<0.01,"HyCloud IO stat parser");
    Assert(!HyCloud.TryParseIoStat("[PULL] 0.0%","PULL",out ioPct,out ioDone,out ioTotal,out ioMbps,out ioEta),"HyCloud IO stat parser rejects non-stat");
    Assert(HyCloud.RemotePullPy.Contains("run_oss_tracked") && HyCloud.RemotePullPy.Contains("'wchar'") && HyCloud.RemotePullPy.Contains("threading"),"HyCloud RemotePullPy tracks wchar IO");
    Assert(HyCloud.RemotePushPy.Contains("run_oss_tracked") && HyCloud.RemotePushPy.Contains("'rchar'") && HyCloud.RemotePushPy.Contains("threading"),"HyCloud RemotePushPy tracks rchar IO");
    foreach(var pyCheck in new[]{new[]{ "ReceiverScript", Transfer.ReceiverScript }, new[]{ "RemotePullPy", HyCloud.RemotePullPy }, new[]{ "RemotePushPy", HyCloud.RemotePushPy }}){
      string tmpPy=Path.Combine(here,"ast_chk_"+pyCheck[0]+".py");
      File.WriteAllText(tmpPy,pyCheck[1],new System.Text.UTF8Encoding(false));
      var astSi=new ProcessStartInfo("python","-c \"import ast,sys; ast.parse(open(sys.argv[1],'r',encoding='utf-8').read())\" \""+tmpPy+"\""){UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true};
      using(var ap=Process.Start(astSi)){string ae=ap.StandardError.ReadToEnd();ap.WaitForExit(5000);Assert(ap.ExitCode==0,pyCheck[0]+" Python syntax valid"+(ae.Length>0?": "+ae.Trim():""));}
      File.Delete(tmpPy);
    }
    string tarDir=Path.Combine(here,"tar_src_"+Guid.NewGuid().ToString("N"));
    string tarSub=Path.Combine(tarDir,"测试视频");
    Directory.CreateDirectory(tarSub);
    string tarSample=Path.Combine(tarSub,"片段1.bin");
    byte[] tarRaw=new byte[150000];new Random(7).NextBytes(tarRaw);File.WriteAllBytes(tarSample,tarRaw);
    string tarSampleHash;
    using(var sha=System.Security.Cryptography.SHA256.Create())tarSampleHash=BitConverter.ToString(sha.ComputeHash(tarRaw)).Replace("-","").ToLowerInvariant();
    string tarOut=Path.Combine(here,"hy_test.tar");
    string tarDst=Path.Combine(here,"tar_dst_"+Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tarDst);
    var tarItems=TransferEngine.CollectItems(new[]{tarSub});
    HyCloud.CreateTar(tarItems,tarOut,null,CancellationToken.None);
    var pyTarSi=new ProcessStartInfo("python","-c \"import tarfile,hashlib,os; tf=tarfile.open(r'"+tarOut+"','r'); tf.extractall(r'"+tarDst+"'); tf.close(); p=os.path.join(r'"+tarDst+"','测试视频','片段1.bin'); print(hashlib.sha256(open(p,'rb').read()).hexdigest())\""){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=System.Text.Encoding.UTF8};
    using(var pt=Process.Start(pyTarSi)){string oh=pt.StandardOutput.ReadToEnd().Trim();pt.WaitForExit(5000);Assert(pt.ExitCode==0 && oh==tarSampleHash,"HyCloud uncompressed UTF-8 TAR round-trip sha256");}
    string csExtractDst=Path.Combine(here,"tar_cs_dst_"+Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(csExtractDst);
    HyCloud.ExtractArchiveLocal(tarOut,csExtractDst,null,CancellationToken.None);
    string csGotHash;
    using(var sha=System.Security.Cryptography.SHA256.Create())csGotHash=BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(Path.Combine(csExtractDst,"测试视频","片段1.bin")))).Replace("-","").ToLowerInvariant();
    Assert(csGotHash==tarSampleHash,"HyCloud pure-C# TAR extract UTF-8 sha256");
    bool safeBlocked=false;
    try{TransferEngine.SafeLocalPath(csExtractDst,"../escape.bin");}catch{safeBlocked=true;}
    Assert(safeBlocked,"SafeLocalPath rejects path traversal");
    File.Delete(tarOut);Directory.Delete(tarDir,true);Directory.Delete(tarDst,true);Directory.Delete(csExtractDst,true);
    var tdHy=new TransferDialog(null,new Machine{Name="恒源云示例",Host="example.gpushare.com",User="root",Port=2222},null);
    tdHy.SwitchToHyCloudForPreview();
    tdHy.SetPreviewState("已选 12 个视频文件，总计 8.42 GB（来源 1 项）",52.0,"52.0%  ·  正在上传至恒源云个人数据…","oss://desklink/desklink_20261225.tar","[打包] 已无压缩封装为 desklink_20261225.tar（不重压视频）\r\n[上传] 正在上传至恒源云个人数据 oss://desklink/desklink_20261225.tar …");
    var thRoot=(FrameworkElement)tdHy.Content;
    thRoot.Measure(new Size(620,double.PositiveInfinity));thRoot.Arrange(new Rect(0,0,620,thRoot.DesiredSize.Height));thRoot.UpdateLayout();
    var thBg=new DrawingVisual();
    using(var dc=thBg.RenderOpen()){dc.DrawRectangle(tdHy.Background,null,new Rect(0,0,620,thRoot.DesiredSize.Height));dc.DrawRectangle(new VisualBrush(thRoot),null,new Rect(0,0,620,thRoot.DesiredSize.Height));}
    var thBmp=new RenderTargetBitmap(620,(int)Math.Ceiling(thRoot.DesiredSize.Height),96,96,PixelFormats.Pbgra32);
    thBmp.Render(thBg);
    var thEnc=new PngBitmapEncoder();thEnc.Frames.Add(BitmapFrame.Create(thBmp));
    using(var fs=File.Create("transfer_hycloud.png"))thEnc.Save(fs);
    tdHy.Close();
    Assert(File.Exists("transfer_hycloud.png"),"HyCloud transfer card preview rendered");
    // Render SSH download & HyCloud download previews
    Action<bool,string,string,string> renderDl=(isHy,outName,stats,log)=>{
      var d=new TransferDialog(null,new Machine{Name="恒源云示例",Host="example.gpushare.com",User="root",Port=2222,UploadDir="/hy-tmp/transbox/exp1",DownloadDir=@"D:\Downloads\DeskLink"},null);
      d.SwitchForPreview(isHy,true);
      d.SetPreviewState("",58.0,stats,isHy?"oss://desklink/desklink_dl_20261225.tar":"videos/result_008.mp4（7/12 个文件）",log);
      var dr=(FrameworkElement)d.Content;
      dr.Measure(new Size(620,double.PositiveInfinity));dr.Arrange(new Rect(0,0,620,dr.DesiredSize.Height));dr.UpdateLayout();
      var dbg=new DrawingVisual();
      using(var dc=dbg.RenderOpen()){dc.DrawRectangle(d.Background,null,new Rect(0,0,620,dr.DesiredSize.Height));dc.DrawRectangle(new VisualBrush(dr),null,new Rect(0,0,620,dr.DesiredSize.Height));}
      var dbmp=new RenderTargetBitmap(620,(int)Math.Ceiling(dr.DesiredSize.Height),96,96,PixelFormats.Pbgra32);
      dbmp.Render(dbg);
      var denc=new PngBitmapEncoder();denc.Frames.Add(BitmapFrame.Create(dbmp));
      using(var fs=File.Create(outName))denc.Save(fs);
      d.Close();
      Assert(File.Exists(outName),outName+" preview rendered");
    };
    renderDl(false,"transfer_ssh_download.png","58.0%  ·  12.4 MB/s  ·  1.16 GB / 2.00 GB  ·  预计剩余 1 分 09 秒","本机保存目录：D:\\Downloads\\DeskLink\r\n远端传输服务已就绪，正在建立 3 条 SSH 并发通道…");
    renderDl(true,"transfer_hycloud_download.png","68.0%  ·  正在从恒源云个人数据下载…  53.5%","[远端] 正在无压缩封装 exp1 -> desklink_dl_20261225.tar...\r\n[下载] 正在从恒源云个人数据下载 oss://desklink/desklink_dl_20261225.tar …");
    Profiles.Write(new List<Machine>());Assert(Profiles.Load().Count==0,"empty list stays empty");
    Session.Ssh=Session.Rdp=Session.Viewer=Code;
    int open=0,peak=0;
    var token=new CancellationTokenSource(10000);
    var tasks=new[]{Route.Legacy,Route.Vnc,Route.X11,Route.Xrdp}.Select(mode=>Task.Run(delegate{
        var m=seed.Copy();m.Mode=mode;m.Host="localhost";
        Session.Tunnel(m,token.Token,delegate{int current=Interlocked.Increment(ref open);lock(seed)peak=Math.Max(peak,current);});
        Interlocked.Decrement(ref open);
    })).ToArray();
    Task.WaitAll(tasks);
    Assert(peak==4,"four concurrent tunnels");
    var files=Directory.GetFiles(here,"ok*.log").Where(f=>File.GetLastWriteTimeUtc(f)>DateTime.UtcNow.AddSeconds(-10)).ToList();
    Assert(files.Count==4,"four distinct ports");
    foreach(var f in files){
        int port=int.Parse(File.ReadAllText(f).Split(':').Last());
        var listener=new TcpListener(IPAddress.Loopback,port);listener.Start();listener.Stop();
    }
    Assert(true,"ports released");Console.WriteLine("Total "+count);return 0;
 }catch(Exception ex){Console.WriteLine(ex.ToString());return 1;}
 }
}
