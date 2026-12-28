using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Serialization;

public enum Route { Auto, Vnc, X11, Legacy, Xrdp, Terminal, Windows }

public class Machine
{
    public string Id = Guid.NewGuid().ToString("N");
    public string Name {get;set;}
    public string Host="", User="", Key="", Jump="";
    public int Port, Desktop=5900;
    public bool Silent;
    public bool Provisioned;
    public string AutoKind="vnc";
    public string UploadDir="~/transbox";
    public string DownloadDir="";
    public Route Mode;
    [XmlIgnore] public string HostLabel {get{return Host;}}
    [XmlIgnore] public string Address {get{return (Mode!=Route.Windows && User!="" ? User+"@" : "")+Host;}}
    [XmlIgnore] public string Badge {get{return new[]{"Linux 远程桌面","VNC · SSH 隧道","x11vnc · SSH","训练机脚本 · SSH","xrdp · SSH","SSH 终端","Windows · RDP"}[(int)Mode];}}
#if CHECKS
    public static Machine Training() {return new Machine{Name="训练机",Host="gpu.example.com",User="demo",Port=22,Mode=Route.Legacy,Silent=true};}
#endif
    public Machine Copy() {return (Machine)MemberwiseClone();}
    public static Machine ParseLogin(string line){
        var match=Regex.Match(line,@"\Assh[ \t]+(?:-p[ \t]*([0-9]{1,5})[ \t]+)?(?:([A-Za-z0-9_][A-Za-z0-9._+-]*)@)?([^\s@]+)(?:[ \t]+-p[ \t]*([0-9]{1,5}))?\z");
        if(!match.Success || (match.Groups[1].Success && match.Groups[4].Success))throw new Exception("请只粘贴 ssh -p 端口 用户@主机。私钥路径和跳板机请单独填写。");
        var m=new Machine{Name="SSH",Host=match.Groups[3].Value.Trim('[',']'),User=match.Groups[2].Value,Port=ParsePort(match.Groups[1].Value+match.Groups[4].Value,true)};
        m.Validate(false);return m;
    }
    public static int ParsePort(string s, bool empty) {
        if(empty && s.Trim()=="") return 0;
        int n;
        if(!Regex.IsMatch(s.Trim(),@"\A[0-9]{1,5}\z") || !int.TryParse(s,out n) || n<1 || n>65535) throw new Exception("端口应为 1 到 65535 之间的整数。");
        return n;
    }
    static void CheckHost(string h) {
        IPAddress addr;
        if(h.Contains(":") && Regex.IsMatch(h,@"\A[0-9a-fA-F:.]+\z") && IPAddress.TryParse(h,out addr))return;
        if(h.Length>253 || !Regex.IsMatch(h,@"\A[A-Za-z0-9_][A-Za-z0-9._-]*\z") || h.Contains(".."))throw new Exception("请填写 IP、域名或 SSH 别名。用户名和端口可分别填写。");
    }
    static void CheckUser(string s) {
        if(!Regex.IsMatch(s,@"\A[A-Za-z0-9_][A-Za-z0-9._+@-]{0,127}\z"))throw new Exception("请检查 SSH 用户名。复杂的登录名可以通过 SSH 配置文件指定。");
    }
    public void Validate(bool checkFile) {
        if(string.IsNullOrWhiteSpace(Name) || Name.Length>80 || Name.Any(char.IsControl))throw new Exception("请填写机器名称，最多 80 个字符。");
        CheckHost(Host);
        if(Port!=0 || Mode==Route.Windows)ParsePort(Port.ToString(),false);
        if(Mode==Route.Windows)return;
        if(User!="")CheckUser(User);
        if(Mode==Route.Auto && Desktop==0)Desktop=5900;
        if(AutoKind!="vnc" && AutoKind!="rdp" && AutoKind!="term")AutoKind="vnc";
        if(string.IsNullOrWhiteSpace(UploadDir))UploadDir="~/transbox";
        if(UploadDir.Any(char.IsControl))throw new Exception("远端目录包含无效字符。");
        if(DownloadDir!=null && DownloadDir.Any(char.IsControl))throw new Exception("本机下载目录包含无效字符。");
        if(Mode!=Route.Terminal && Mode!=Route.Auto)ParsePort(Desktop.ToString(),false);
        if(Mode==Route.Legacy && Desktop!=5900)throw new Exception("原训练机脚本固定使用 VNC 端口 5900。");
        if(Key!=""){
            if(!Regex.IsMatch(Key,@"\A[a-zA-Z]:[\\/]") || Key.Any(char.IsControl) || Key.IndexOfAny(Path.GetInvalidPathChars())>=0 || Key.Contains("%"))throw new Exception("私钥请填写本机文件的完整路径，或点击“浏览”选择。");
            if(checkFile && !File.Exists(Key))throw new Exception("找不到指定的私钥文件，请重新选择。");
        }
        if(Jump!=""){
            var match=Regex.Match(Jump,@"\A(?:([a-zA-Z0-9_][a-zA-Z0-9._+-]*)@)?(\[[0-9a-fA-F:.]+\]|[a-zA-Z0-9_][a-zA-Z0-9_.-]*)(?::([0-9]{1,5}))?\z");
            if(!match.Success)throw new Exception("跳板机格式应为 SSH 别名或 user@host:22。多级跳板请使用 SSH 配置文件。");
            CheckHost(match.Groups[2].Value.Trim('[',']'));
            if(match.Groups[3].Success)ParsePort(match.Groups[3].Value,false);
        }
    }
    public string RdpAddress(){return (Host.Contains(":")?"["+Host+"]":Host)+":"+Port;}
}

static class Profiles
{
    public static string FilePath;
    static void CopyVaultFiles(string srcXml, string dstXml){
        try{
            string srcVault=Path.Combine(Path.GetDirectoryName(srcXml),"vault");
            if(!Directory.Exists(srcVault))return;
            string dstVault=Path.Combine(Path.GetDirectoryName(dstXml),"vault");
            Directory.CreateDirectory(dstVault);
            foreach(string f in Directory.GetFiles(srcVault,"*.cred")){
                string target=Path.Combine(dstVault,Path.GetFileName(f));
                if(!File.Exists(target))File.Copy(f,target,false);
            }
        }catch{}
    }
    public static void Initialize(){
        string sid=System.Security.Principal.WindowsIdentity.GetCurrent().User.Value;
        string old=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"ReBotRemoteDesktop","machines.xml");
        string local=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"数据",sid,"machines.xml");
        string fallback=Path.Combine(Path.GetDirectoryName(old),"v3","machines.xml");
        if(File.Exists(local)){FilePath=local;return;}
        string baseTrim=AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);
        string parentDir=baseTrim.EndsWith(":") ? null : Path.GetDirectoryName(baseTrim);
        var legacyCandidates=new List<string>();
        // Only the installation that registered this location can migrate a moved profile.
        using (var reg = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\ReBotRemoteDesktop\Desktop3")) {
            if (reg != null) {
                var installed = reg.GetValue("Location") as string;
                var previous = reg.GetValue("PreviousLocation") as string;
                if (installed!=null && string.Equals(installed.TrimEnd('\\','/'),baseTrim,StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(previous) && Regex.IsMatch(previous,@"^[a-zA-Z]:[\\/]"))
                    legacyCandidates.Add(Path.Combine(previous,"数据",sid,"machines.xml"));
            }
        }
        if(!string.IsNullOrEmpty(parentDir))legacyCandidates.Add(Path.Combine(parentDir,"远程桌面","数据",sid,"machines.xml"));
        legacyCandidates.Add(fallback);
        legacyCandidates.Add(old);
        string source=legacyCandidates.FirstOrDefault(File.Exists);
        var initial=source!=null?ReadFrom(source):new List<Machine>();
        FilePath=local;
        try{
            Write(initial);
            if(source!=null)CopyVaultFiles(source,FilePath);
        }
        catch(UnauthorizedAccessException){
            FilePath=fallback;if(File.Exists(fallback))return;Write(initial);
            if(source!=null)CopyVaultFiles(source,FilePath);
        }
        catch(IOException){
            FilePath=fallback;if(File.Exists(fallback))return;Write(initial);
            if(source!=null)CopyVaultFiles(source,FilePath);
        }
    }
    static XmlSerializer codec=new XmlSerializer(typeof(List<Machine>));
    public static List<Machine> Load(){
        if(!File.Exists(FilePath)){
#if CHECKS
            return new List<Machine>{Machine.Training()};
#else
            return new List<Machine>();
#endif
        }
        return ReadFrom(FilePath);
    }
    public static List<Machine> ReadFrom(string path){
        using(var reader=XmlReader.Create(path,new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=4194304})){
            var all=(List<Machine>)codec.Deserialize(reader);
            var ids=new HashSet<string>();
            foreach(var m in all){
                m.Validate(false);
                if(!ids.Add(m.Id)||!Regex.IsMatch(m.Id,@"\A[0-9a-f]{32}\z"))throw new Exception("机器编号异常。");
            }
            return all;
        }
    }
    public static List<Machine> Merge(List<Machine> saved,List<Machine> incoming){
        var combined=new List<Machine>(saved);
        foreach(var incomingMachine in incoming){
            var m=incomingMachine.Copy();
            if(combined.Any(a=>a.Id==m.Id))continue;
            string original=m.Name;
            for(int n=2;combined.Any(a=>string.Equals(a.Name,m.Name,StringComparison.OrdinalIgnoreCase));n++)
                m.Name=original.Substring(0,Math.Min(70,original.Length))+" ("+n+")";
            m.Silent=false;
            m.Provisioned=false;
            combined.Add(m);
        }
        return combined;
    }
    public static void Write(List<Machine> all){WriteTo(FilePath,all,true);}
    public static void WriteTo(string path,List<Machine> all,bool backup){
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{
            using(var writer=XmlWriter.Create(temp,new XmlWriterSettings{Encoding=new UTF8Encoding(false),Indent=true}))codec.Serialize(writer,all);
            if(File.Exists(path))File.Replace(temp,path,backup?path+".bak":null);
            else File.Move(temp,path);
        }finally{if(File.Exists(temp))File.Delete(temp);}
    }
}
