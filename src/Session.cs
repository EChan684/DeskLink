using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

static class Session {
    internal static string Ssh {
        get {
#if CHECKS
            if(testSsh!=null)return testSsh;
#endif
            return SshTools.Current.Client;
        }
#if CHECKS
        set {testSsh=value;}
#endif
    }
#if CHECKS
    static string testSsh;
#endif
    internal static string Rdp=Path.Combine(Environment.SystemDirectory,"mstsc.exe");
    internal static string Viewer=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"tvnviewer.exe");
    [DllImport("kernel32.dll")] static extern bool AllocConsole();
    [DllImport("kernel32.dll")] static extern IntPtr GetConsoleWindow();
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd,int how);
    [DllImport("iphlpapi.dll")] static extern uint GetExtendedTcpTable(IntPtr table,ref int size,bool sort,int af,int kind,int reserved);
    internal static bool Owns(int pid,int port){
        int n=0;
        GetExtendedTcpTable(IntPtr.Zero,ref n,false,2,3,0);
        if(n<4)throw new Exception("无法读取本地监听端口。");
        IntPtr ptr=Marshal.AllocHGlobal(n);
        try{
            uint result=GetExtendedTcpTable(ptr,ref n,false,2,3,0);
            if(result==122)return false;
            if(result!=0)throw new Exception("无法确认 SSH 隧道端口。");
            int count=Marshal.ReadInt32(ptr);
            for(int i=0;i<count;i++){
                int pos=4+i*24;
                if(Marshal.ReadInt32(ptr,pos+20)==pid && Marshal.ReadInt32(ptr,pos+4)==0x0100007F &&
                   (Marshal.ReadByte(ptr,pos+8)*256+Marshal.ReadByte(ptr,pos+9))==port)return true;
            }
            return false;
        }finally{Marshal.FreeHGlobal(ptr);}
    }
    static readonly object portLock=new object();
    static readonly Dictionary<int,long> recentPorts=new Dictionary<int,long>();
    static readonly Random portRng=new Random();
    internal static int FreePort(){
        lock(portLock){
            long now=Environment.TickCount;
            var stale=recentPorts.Where(kv=>unchecked((int)(now-kv.Value))>10000).Select(kv=>kv.Key).ToList();
            foreach(int k in stale)recentPorts.Remove(k);
            // Try random ports below Windows dynamic range (49152-65535) to avoid ephemeral-port steal races.
            for(int i=0;i<48;i++){
                int candidate=portRng.Next(20000,48000);
                if(recentPorts.ContainsKey(candidate))continue;
                TcpListener l=null;
                try{
                    l=new TcpListener(IPAddress.Loopback,candidate);
                    l.ExclusiveAddressUse=true;l.Start();
                    int p=((IPEndPoint)l.LocalEndpoint).Port;
                    recentPorts[p]=now;return p;
                }catch(SocketException){
                }finally{if(l!=null)try{l.Stop();}catch{}}
            }
            var held=new List<TcpListener>();
            try{
                for(int i=0;i<32;i++){
                    var l=new TcpListener(IPAddress.Loopback,0);
                    l.ExclusiveAddressUse=true;l.Start();
                    held.Add(l);
                    int p=((IPEndPoint)l.LocalEndpoint).Port;
                    if(!recentPorts.ContainsKey(p)){recentPorts[p]=now;return p;}
                }
                int last=((IPEndPoint)held[held.Count-1].LocalEndpoint).Port;
                recentPorts[last]=now;return last;
            }finally{foreach(var l in held)try{l.Stop();}catch{}}
        }
    }
    // Apply Windows command line quoting to each individual argument. Never invoke a local shell.
    static string Quote(string s){
        if(s.Length>0 && s.IndexOfAny(new[]{' ','\t','\r','\n','"'})<0)return s;
        var b=new StringBuilder("\""); int slashes=0;
        foreach(var c in s) {
            if(c=='\\'){slashes++;continue;}
            b.Append('\\',c=='"'?2*slashes+1:slashes);slashes=0;b.Append(c);
        }
        return b.Append('\\',2*slashes).Append('"').ToString();
    }
    static ProcessStartInfo StartInfo(string exe,IEnumerable<string> args,bool hide){
        if(!File.Exists(exe))throw new Exception("找不到连接组件 "+exe);
        return new ProcessStartInfo(exe,string.Join(" ",args.Select(Quote))){UseShellExecute=false,CreateNoWindow=hide,WorkingDirectory=AppDomain.CurrentDomain.BaseDirectory};
    }
    internal static string TargetGeometry(){
        try{
            var b=System.Windows.Forms.Screen.PrimaryScreen.Bounds;
            double aspect=(double)b.Width/Math.Max(1,b.Height);
            int w=1920;
            int h=(int)Math.Round(w/aspect);
            if(h>1200){h=1200;w=(int)Math.Round(h*aspect);}
            w=Math.Max(1280,Math.Min(1920,(w/8)*8));
            h=Math.Max(720,Math.Min(1200,(h/8)*8));
            return w+"x"+h;
        }catch{return "1920x1080";}
    }
    static bool IsRdp(Machine m){return m.Mode==Route.Xrdp || (m.Mode==Route.Auto && m.AutoKind=="rdp");}
    static bool IsTerminal(Machine m){return m.Mode==Route.Terminal || (m.Mode==Route.Auto && m.AutoKind=="term");}
    internal static List<string> Arguments(Machine m,int local){
        bool term=IsTerminal(m);
        bool rdp=IsRdp(m);
        string geom=TargetGeometry();
        var a=new List<string>{"-a","-o","StrictHostKeyChecking=accept-new","-o","ConnectTimeout=15","-o","ServerAliveInterval=30","-o","ServerAliveCountMax=3"};
        if(m.Port>0)a.AddRange(new[]{"-p",m.Port.ToString()});
        if(m.User!="")a.AddRange(new[]{"-l",m.User});
        if(m.Key!="")a.AddRange(new[]{"-i",m.Key,"-o","IdentitiesOnly=yes"});
        if(m.Jump!="")a.AddRange(new[]{"-J",m.Jump});
        if(!term){
            if(m.Silent && !Vault.Has(m.Id))a.AddRange(new[]{"-o","BatchMode=yes"});
            a.AddRange(new[]{"-T","-o","ExitOnForwardFailure=yes","-L","127.0.0.1:"+local+":127.0.0.1:"+m.Desktop});
            if(m.Mode==Route.Vnc || rdp)a.Add("-N");
        }
        a.Add(m.Host);
        if(m.Mode==Route.Auto && !rdp && !term)
            a.Add("REBOT_GEOM="+geom+" sh -c 'if [ -x \"$HOME/.config/rebot-remote-desktop/auto_start.sh\" ]; then exec sh \"$HOME/.config/rebot-remote-desktop/auto_start.sh\"; elif [ -x \"$HOME/start_remote_desktop.sh\" ]; then exec sh \"$HOME/start_remote_desktop.sh\"; else echo REBOT_NOT_PROVISIONED; exit 1; fi' && echo REBOT_START_OK && exec cat");
        if(m.Mode==Route.Legacy)
            a.Add("REBOT_GEOM="+geom+" sh ~/start_remote_desktop.sh && echo REBOT_START_OK && exec cat");
        if(m.Mode==Route.X11)
            a.Add("command -v x11vnc >/dev/null || { echo REBOT_NO_X11VNC; exit 1; }; "+
                  "test -s ~/.vnc/passwd || { echo REBOT_NO_VNCPASS; exit 1; }; "+
                  "auth=/run/user/$(id -u)/gdm/Xauthority; test -r \"$auth\" || auth=\"$HOME/.Xauthority\"; "+
                  "test -r \"$auth\" || { echo REBOT_NO_XAUTH; exit 1; }; "+
                  "DISPLAY=:0 XAUTHORITY=\"$auth\" xset dpms force on >/dev/null 2>&1 || true; "+
                  "DISPLAY=:0 XAUTHORITY=\"$auth\" xset s reset >/dev/null 2>&1 || true; "+
                  "disp=:0; vauth=\"$auth\"; "+
                  "if command -v xrandr >/dev/null && DISPLAY=:0 XAUTHORITY=\"$auth\" xrandr --listmonitors 2>/dev/null | grep -q '^Monitors: 0$'; then "+
                  "  if command -v Xephyr >/dev/null && command -v gnome-shell >/dev/null; then "+
                  "    mkdir -p \"$HOME/.cache\"; vauth=\"$HOME/.cache/rebot-xephyr.auth\"; "+
                  "    if ! pgrep -u \"$(id -u)\" -f '[X]ephyr :1 ' >/dev/null 2>&1; then "+
                  "      cookie=$(mcookie 2>/dev/null || python3 -c \"import secrets; print(secrets.token_hex(16))\"); "+
                  "      rm -f \"$vauth\"; touch \"$vauth\"; chmod 600 \"$vauth\"; xauth -f \"$vauth\" add :1 . \"$cookie\"; "+
                  "      nohup env DISPLAY=:0 XAUTHORITY=\"$auth\" Xephyr :1 -screen 1920x1080 -auth \"$vauth\" -nolisten tcp -noreset >\"$HOME/.cache/rebot-xephyr.log\" 2>&1 </dev/null & "+
                  "      echo $! >\"$HOME/.cache/rebot-xephyr.pid\"; "+
                  "      i=0; while [ $i -lt 20 ]; do DISPLAY=:1 XAUTHORITY=\"$vauth\" xrandr --query >/dev/null 2>&1 && break; i=$((i+1)); sleep 0.5; done; "+
                  "    fi; "+
                  "    gspid=$(cat \"$HOME/.cache/rebot-gs.pid\" 2>/dev/null || true); "+
                  "    if [ -z \"$gspid\" ] || ! kill -0 \"$gspid\" 2>/dev/null || ! DISPLAY=:1 XAUTHORITY=\"$vauth\" xwininfo -root -tree 2>/dev/null | grep -qi 'gnome-shell'; then "+
                  "      rt=\"/tmp/rebot-runtime-$(id -u)\"; mkdir -p \"$rt\"; chmod 700 \"$rt\"; "+
                  "      nohup env -u WAYLAND_DISPLAY XDG_RUNTIME_DIR=\"$rt\" DISPLAY=:1 XAUTHORITY=\"$vauth\" XDG_SESSION_TYPE=x11 GNOME_SHELL_SESSION_MODE=ubuntu XDG_CURRENT_DESKTOP=ubuntu:GNOME DESKTOP_SESSION=ubuntu LIBGL_ALWAYS_SOFTWARE=1 dbus-run-session -- gnome-shell --x11 --sm-disable >\"$HOME/.cache/rebot-gs.log\" 2>&1 </dev/null & "+
                  "      echo $! >\"$HOME/.cache/rebot-gs.pid\"; "+
                  "      i=0; while [ $i -lt 24 ]; do DISPLAY=:1 XAUTHORITY=\"$vauth\" xwininfo -root -tree 2>/dev/null | grep -qi 'gnome-shell' && break; i=$((i+1)); sleep 0.5; done; sleep 1; "+
                  "    fi; "+
                  "    DISPLAY=:1 XAUTHORITY=\"$vauth\" xrandr -s 1920x1080 >/dev/null 2>&1 || true; "+
                  "    disp=:1; "+
                  "  else echo REBOT_NO_MONITOR; exit 1; fi; "+
                  "fi; "+
                  "exec x11vnc -norc -display \"$disp\" -auth \"$vauth\" -localhost -no6 -xrandr resize -rfbauth \"$HOME/.vnc/passwd\" -rfbport "+m.Desktop+" -once -noxdamage");
        return a;
    }
    internal static void Run(Machine m){
        m.Validate(true);
        if(m.Mode==Route.Windows){
            var wa=System.Windows.Forms.Screen.PrimaryScreen.WorkingArea;
            int rw=(int)(wa.Width*0.95), rh=(int)(wa.Height*0.95);
            Process.Start(StartInfo(Rdp,new[]{"/v:"+m.RdpAddress(),"/w:"+rw,"/h:"+rh},false)).Dispose();return;
        }
        if(IsTerminal(m)){
            if(!AllocConsole() && GetConsoleWindow()==IntPtr.Zero)throw new Exception("无法打开 SSH 登录窗口。");
            Console.Title=m.Name+" · OpenSSH";
            var tsi=StartInfo(Ssh,Arguments(m,0),false);
            if(Vault.Has(m.Id))Vault.AttachAskPass(tsi,m.Id);
            using(var shell=Process.Start(tsi)){
                shell.WaitForExit();
                if(shell.ExitCode==255){Console.WriteLine("\r\nSSH connection closed. Press Enter to exit.");Console.ReadLine();}
            }
            return;
        }
        bool useSilent=m.Silent || Vault.Has(m.Id);
        if(!useSilent){
            // Quick probe: if key auth works, proceed silently; otherwise prompt password once and encrypt locally with DPAPI.
            var probeArgs=Provision.BuildSshBaseArgs(m,true);probeArgs.Add("-T");probeArgs.Add(m.Host);probeArgs.Add("true");
            var psi=StartInfo(Ssh,probeArgs,true);
            bool keyOk=false;
            try{using(var pp=Process.Start(psi)){keyOk=pp.WaitForExit(6000)&&pp.ExitCode==0;}}catch{}
            if(!keyOk){
                var app0=Application.Current??new Application();
                string entered=Vault.PromptPassword(null,m,null);
                if(string.IsNullOrEmpty(entered))return;
                useSilent=true;
            }
        }
        var cancel=new CancellationTokenSource();
        var note=new TextBlock{Text="正在建立安全桌面通道…\n"+m.Address,FontSize=17,Padding=new Thickness(22),TextWrapping=TextWrapping.Wrap,Background=System.Windows.Media.Brushes.White,Foreground=System.Windows.Media.Brushes.Black};
        var progress=new Window{Title=m.Name+" · "+Brand.Name,Width=390,SizeToContent=SizeToContent.Height,Content=note,WindowStartupLocation=WindowStartupLocation.CenterScreen,ResizeMode=ResizeMode.NoResize};
        Brand.ApplyToWindow(progress);
        DesktopBar bar=null;
        Exception problem=null;
        progress.Closing+=delegate{cancel.Cancel();};
        Task run=null;
        progress.Loaded+=delegate{
            if(run!=null)return;
            run=Task.Run(delegate{
                try{
                    Tunnel(m,cancel.Token,
                        delegate{progress.Dispatcher.BeginInvoke(new Action(progress.Hide));},
                        (viewer,hwnd)=>{
                            progress.Dispatcher.BeginInvoke(new Action(delegate{
                                if(bar!=null)return;
                                bar=new DesktopBar(m,viewer,hwnd);
                                bar.Show();
                            }));
                        });
                }
                catch(Exception e){problem=e;}
                finally{
                    progress.Dispatcher.BeginInvoke(new Action(delegate{
                        if(bar!=null){try{bar.Close();}catch{}}
                        progress.Close();
                    }));
                }
            });
        };
        var app=Application.Current??new Application();app.Run(progress);
        if(run!=null)run.Wait();
        if(problem!=null && !(problem is OperationCanceledException))throw problem;
    }
    internal static string[] BuildViewerArgs(int port){
        return new[]{"127.0.0.1::"+port,"-scale=auto","-showcontrols=no","-warnfullscr=no"};
    }
    internal static void Tunnel(Machine m,CancellationToken cancel,Action opened){
        Tunnel(m,cancel,opened,null);
    }
    internal static void Tunnel(Machine m,CancellationToken cancel,Action opened,Action<Process,IntPtr> onViewer){
        int port=FreePort();
        bool rdp=IsRdp(m);
        bool startup=m.Mode==Route.Legacy || m.Mode==Route.X11 || (m.Mode==Route.Auto && !rdp && !IsTerminal(m));
        bool hide=m.Silent || Vault.Has(m.Id);
        var si=StartInfo(Ssh,Arguments(m,port),hide);
        if(Vault.Has(m.Id))Vault.AttachAskPass(si,m.Id);
        si.RedirectStandardOutput=startup;
        si.RedirectStandardInput=startup && hide;
        si.RedirectStandardError=hide;
        if(hide)si.StandardErrorEncoding=Encoding.UTF8;
        if(startup)si.StandardOutputEncoding=Encoding.UTF8;
        var errors=new StringBuilder();
        Action<string> log=delegate(string line){if(line!=null)lock(errors){if(errors.Length<1600)errors.AppendLine(line);}};
        using(var ssh=new Process{StartInfo=si})
        using(var ready=new ManualResetEventSlim(!startup)){
            if(startup)ssh.OutputDataReceived+=delegate(object s,DataReceivedEventArgs e){
                if(e.Data==((m.Mode==Route.Legacy || m.Mode==Route.Auto)?"REBOT_START_OK":"PORT="+m.Desktop))ready.Set();
                else log(e.Data);
            };
            if(hide)ssh.ErrorDataReceived+=delegate(object s,DataReceivedEventArgs e){log(e.Data);};
            ssh.Start();
            try{
                if(startup)ssh.BeginOutputReadLine();
                if(hide)ssh.BeginErrorReadLine();
                var timer=Stopwatch.StartNew();
                while(true){
                    cancel.ThrowIfCancellationRequested();
                    if(ssh.HasExited || timer.Elapsed.TotalSeconds>(hide?55:300)){
                        if(ssh.HasExited)ssh.WaitForExit();
                        string detail;lock(errors)detail=errors.ToString().Trim();
                        if(detail.IndexOf("Permission denied",StringComparison.OrdinalIgnoreCase)>=0){Vault.Delete(m.Id);detail="SSH 身份认证失败，已清除失效的本机凭据，请重试并重新输入密码。";}
                        if(detail.Contains("REBOT_NO_X11VNC"))detail="目标机器未安装 x11vnc。";
                        if(detail.Contains("REBOT_NO_VNCPASS"))detail="请先在目标机配置自己的 ~/.vnc/passwd 文件。";
                        if(detail.Contains("REBOT_NO_XAUTH"))detail="找不到当前用户的 X11 登录会话。";
                        if(detail.Contains("REBOT_NO_MONITOR"))detail="远端桌面 :0 当前未检测到已连接的显示器（Monitors: 0），直接打开会黑屏。\n请在远端主机开启/接入显示器、插上 HDMI 虚拟显示器插头，或为 Xorg 配置虚拟显示器后重试。";
                        if(detail.Contains("REBOT_NOT_PROVISIONED"))detail="尚未完成远端环境初始化，请在高级设置点击「重新配置环境」或重新保存。";
                        if(detail.Contains("REBOT_NO_DESKTOP"))detail="远端未找到可用的桌面或 VNC 服务，请点击「重新配置环境」自动补齐。";
                        throw new Exception("未能建立桌面连接。请检查网络、SSH 登录及远端桌面服务。"+(hide?"\n如需重新输入密码或验证码，请重试连接。":"")+"\n\n"+detail);
                    }
                    if(ready.IsSet && Owns(ssh.Id,port))break;
                    Thread.Sleep(130);
                }
                cancel.ThrowIfCancellationRequested();
                if(!hide)ShowWindow(GetConsoleWindow(),6);
                string[] vArgs;
                if(rdp){
                    var wa=System.Windows.Forms.Screen.PrimaryScreen.WorkingArea;
                    vArgs=new[]{"/v:127.0.0.1:"+port,"/w:"+(int)(wa.Width*0.95),"/h:"+(int)(wa.Height*0.95)};
                }else{
                    vArgs=BuildViewerArgs(port);
                }
                using(var viewer=Process.Start(StartInfo(rdp?Rdp:Viewer,vArgs,false))){
                    if(opened!=null)opened();
                    if(!rdp && string.Equals(Path.GetFileName(Viewer),"tvnviewer.exe",StringComparison.OrdinalIgnoreCase)){
                        Task.Run(delegate{
                            try{
                                for(int i=0;i<35;i++){
                                    Thread.Sleep(180);
                                    if(viewer.HasExited)return;
                                    viewer.Refresh();
                                    if(viewer.MainWindowHandle!=IntPtr.Zero){
                                        IntPtr vh=viewer.MainWindowHandle;
                                        Brand.StampViewerWindow(vh,m.Name);
                                        ShowWindow(vh,3);
                                        if(onViewer!=null)onViewer(viewer,vh);
                                        return;
                                    }
                                }
                            }catch{}
                        });
                    }
                    while(!viewer.WaitForExit(450)) {
                        if(ssh.HasExited && !viewer.WaitForExit(1200) && (m.Mode!=Route.X11 || ssh.ExitCode!=0))throw new Exception("SSH 隧道已断开，请关闭失去连接的桌面窗口后重新连接。");
                    }
                }
            }finally{
                try{if(!ssh.HasExited)ssh.Kill();ssh.WaitForExit();}catch(InvalidOperationException){}
            }
        }
    }
}
