import msilib as m
from msilib import schema,sequence
from pathlib import Path
import os,shutil,win32com.client,gc,uuid
root=Path(__file__).resolve().parent
os.chdir(root)
build=root/'msibuild'
build.mkdir(exist_ok=True)
path=build/('Release-'+uuid.uuid4().hex+'.msi')
product='{7F2C4A89-1E5B-4D30-8C62-9A1B5E3F0413}'
upgrade='{5C8ED43A-8E41-4361-B7DC-85592C66D534}'
def initpage():
    i=win32com.client.Dispatch("WindowsInstaller.Installer")
    db=i.OpenDatabase(str(path),3)
    (build/'page.idt').write_bytes(b'\r\n\r\n936\t_ForceCodepage\r\n')
    db.Import(str(build),'page.idt')
    db.Commit()
initpage()
gc.collect()
db=m.OpenDatabase(str(path),m.MSIDBOPEN_TRANSACT)
for t in schema.tables:t.create(db)
def add(k,*data):m.add_data(db,k,list(data))
m.add_data(db,'_Validation',schema._Validation_records)
si=db.GetSummaryInformation(20)
for k,v in [(m.PID_CODEPAGE,936),(m.PID_TEMPLATE,"x64;2052"),(m.PID_TITLE,"Installation Database"),(m.PID_SUBJECT,"DeskLink"),(m.PID_AUTHOR,"DeskLink"),(m.PID_PAGECOUNT,500),(m.PID_WORDCOUNT,10),(m.PID_REVNUMBER,m.gen_uuid()),(m.PID_APPNAME,"Windows Installer")]:
    si.SetProperty(k,v)
si.Persist()
reg=r'Software\ReBotRemoteDesktop\Desktop3'
add('Property',('ProductCode',product),('ProductVersion','3.1.3'),('ProductLanguage','2052'),('Manufacturer','DeskLink'),('ProductName','DeskLink'),('UpgradeCode',upgrade),('INSTALLLEVEL','1'),('ARPINSTALLLOCATION','[INSTALLFOLDER]'),('ARPNOMODIFY','1'),('ARPPRODUCTICON','Remote.ico'),('DefaultUIFont','Body'),('SecureCustomProperties','INSTALLFOLDER;PREVDIR;PROFILEFROM;DL_OLDER;DL_NEWER;NETRELEASE'))
add('Upgrade',(upgrade,'3.0.0','3.1.3',None,256,None,'DL_OLDER'),
              (upgrade,'3.1.3',None,None,2,None,'DL_NEWER'))
add('LaunchCondition',('Installed OR VersionNT64','请在 64 位 Windows 上安装 DeskLink。'),
    ('Installed OR NOT DL_NEWER','已安装更高版本的 DeskLink。'),
    ('Installed OR (NETRELEASE AND NETRELEASE >= "#528040")','请先安装 Microsoft .NET Framework 4.8 或更高版本，再运行此安装包。'))
add('Directory',('TARGETDIR',None,'SourceDir'),('DesktopFolder','TARGETDIR','.'),('ProgramMenuFolder','TARGETDIR','.'),('LocalAppDataFolder','TARGETDIR','.'),('INSTALLFOLDER','LocalAppDataFolder','DeskLink'),('SSHFolder','INSTALLFOLDER','OpenSSH'))
add('Feature',('Main',None,'DeskLink','DeskLink 远程桌面与多通道传输客户端',1,1,'INSTALLFOLDER',0))
add('AppSearch',('PREVDIR','Previous'),('PROFILEFROM','OldProfileRoot'),('NETRELEASE','NetFull'))
add('RegLocator',('Previous',1,reg,'Location',18),('OldProfileRoot',1,reg,'PreviousLocation',18),('NetFull',2,r'SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full','Release',18))
add('CustomAction',('RestoreFolder',51,'INSTALLFOLDER','[PREVDIR]'),('RememberProfile',51,'PROFILEFROM','[PREVDIR]'),('SetArp',51,'ARPINSTALLLOCATION','[INSTALLFOLDER]'))
add('Registry',('RegDir',1,reg,'Location','[INSTALLFOLDER]','Links'),('OldRegDir',1,reg,'PreviousLocation','[PROFILEFROM]','Links'))
add('Component',('Links','{A5019D9A-A060-4937-80CE-71563815431D}','INSTALLFOLDER',260,None,'RegDir'))
add('FeatureComponents',('Main','Links'))
add('Icon',('Remote.ico',m.Binary(str(root/'src'/'app.ico'))))
for k,place in [('Menu','ProgramMenuFolder'),('Desktop','DesktopFolder')]:
    add('Shortcut',(k,place,'DeskLink','Links','[#RemoteExe]',None,'DeskLink',None,'Remote.ico',0,1,'INSTALLFOLDER'))
files=[
('RemoteExe','DeskLink.exe','DESKLINK.EXE','{AB2339E7-C281-4275-9D51-3ACF822F35FF}','3.1.3.0'),
('Viewer','tvnviewer.exe','VIEWER.EXE','{94504BC2-6FB9-47E1-9756-99E632314320}','2.8.85.0'),
('Readme','使用说明.txt','HELP.TXT','{30CE3075-0047-4D82-9FC7-C78E46E02DFF}',None)]
ssh_files=[
    ('Client','ssh.exe','SSH.EXE','10.4.0.0'),
    ('Keygen','ssh-keygen.exe','KEYGEN.EXE','10.4.0.0'),
    ('Crypto','libcrypto.dll','LIBCRYPT.DLL','4.3.3.0'),
    ('PKCS','ssh-pkcs11-helper.exe','PKCSHELP.EXE','10.4.0.0'),
    ('SK','ssh-sk-helper.exe','SKHELP.EXE','10.4.0.0'),
    ('License','LICENSE.txt','LICENSE.TXT',None),
    ('Notice','NOTICE.txt','NOTICE.TXT',None)]
import hashlib
for key,filename,short,version in ssh_files:
    package_file=root/'payload'/'OpenSSH'/filename
    digest=hashlib.sha256(package_file.read_bytes()).hexdigest().upper()
    if version and digest not in (root/'src'/'SshHashes.cs').read_text(encoding='utf-8'):
        raise ValueError('Unexpected OpenSSH binary: '+filename)
    component='{'+str(uuid.uuid5(uuid.UUID(upgrade), 'OpenSSH/'+filename)).upper()+'}'
    files.append(('SSH'+key,filename,short,component,version))
items=[]
for index,(key,filename,short,comp,version) in enumerate(files,1):
    ssh=key.startswith('SSH')
    src=root/'payload'/('OpenSSH' if ssh else '')/filename
    item=build/short
    shutil.copyfile(src,item)
    items.append((str(item),key))
    add('Component',(key,comp,'SSHFolder' if ssh else 'INSTALLFOLDER',256,None,key))
    add('FeatureComponents',('Main',key))
    long_name=short+'|'+filename if short.lower()!=filename.lower() else filename
    add('File',(key,key,long_name,src.stat().st_size,version,None,512,index))
cab=build/(uuid.uuid4().hex+'.cab')
m.FCICreate(str(cab),items)
add('Media',(1,len(items),None,'#Remote.cab',None,None))
m.add_stream(db,'Remote.cab',str(cab))
# AppSearch and FindRelatedProducts must precede the prerequisite check.
choose=[('RestoreFolder','PREVDIR AND NOT INSTALLFOLDER',751)]
def ordered(rows):
    overrides={'LaunchConditions':450,'RemoveExistingProducts':1510}
    return [(a,c,overrides.get(a,n)) for a,c,n in rows if n>0]
add('InstallExecuteSequence',*ordered(sequence.InstallExecuteSequence),*choose,('RememberProfile','PREVDIR AND NOT Installed AND NOT (INSTALLFOLDER ~= PREVDIR)',1040),('SetArp',None,1050))
add('InstallUISequence',*ordered(sequence.InstallUISequence),*choose,('Welcome','NOT Installed',1210),('Maintain','Installed AND NOT REMOVE AND NOT REINSTALL',1211),('ExitDialog',None,-1),('FatalError',None,-3),('UserExit',None,-2))
add('AdminExecuteSequence',*sequence.AdminExecuteSequence)
add('AdminUISequence',*ordered(sequence.AdminUISequence))
add('TextStyle',('Body','Microsoft YaHei UI',10,0x302419,0),('Head','Microsoft YaHei UI',15,0x302419,1),('Minor','Microsoft YaHei UI',9,0x614D39,0))
d=m.Dialog(db,'Welcome',50,50,380,220,3,'DeskLink 3.1','Folder','Install','Cancel')
d.text('Title',17,13,344,24,3,'{\\Head}安装 DeskLink')
d.text('Details',17,43,344,25,3,'为当前用户安装，并在桌面和开始菜单创建快捷方式。')
d.text('Location',17,75,344,15,3,'安装位置（可直接编辑）')
d.control('Folder','PathEdit',17,94,274,21,3,'INSTALLFOLDER',None,'Browse',None)
browse=d.pushbutton('Browse',298,94,65,21,3,'浏览…','Install')
browse.event('[PickDir]','[INSTALLFOLDER]','1',1)
browse.event('SpawnDialog','BrowseFolder','1',2)
d.text('Tip',17,128,346,42,3,'{\\Minor}请选择有写入权限的独立文件夹。升级时可沿用原目录。\\n优先使用系统 OpenSSH，不可用时自动切换到内置客户端。'.replace('\\n','\r\n'))
d.line('Rule',0,174,380,1)
ok=d.pushbutton('Install',223,186,66,22,3,'安装','Cancel')
ok.event('SetTargetPath','INSTALLFOLDER','1',1)
ok.event('EndDialog','Return','1',2)
d.pushbutton('Cancel',297,186,66,22,3,'取消','Folder').event('EndDialog','Exit')
# Use a temporary property so that Cancel never changes INSTALLFOLDER.
d=m.Dialog(db,'BrowseFolder',50,50,380,276,3,'选择 DeskLink 安装目录','Folders','OK','Back')
d.text('Label',15,10,350,18,3,'选择驱动器和安装文件夹')
d.control('Volume','DirectoryCombo',15,32,211,90,0x30003,'PickDir',None,'Up',None)
d.pushbutton('Up',231,31,60,20,3,'上一级','New').event('DirectoryListUp','0','1',1)
d.pushbutton('New',296,31,69,20,3,'新建文件夹','Folders').event('DirectoryListNew','0','1',1)
d.control('Folders','DirectoryList',15,57,350,129,3,'PickDir',None,'Path',None)
d.text('Hint',15,192,350,14,3,'安装到此目录')
d.control('Path','PathEdit',15,209,350,20,3,'PickDir',None,'OK',None)
done=d.pushbutton('OK',225,242,67,22,3,'确定','Back')
done.event('[INSTALLFOLDER]','[PickDir]','1',1)
done.event('SetTargetPath','INSTALLFOLDER','1',2)
done.event('EndDialog','Return','1',3)
d.pushbutton('Back',298,242,67,22,3,'取消','Volume').event('EndDialog','Return')
d=m.Dialog(db,'Maintain',50,50,360,150,3,'DeskLink','Repair','Repair','Cancel')
d.text('Title',17,14,325,25,3,'{\\Head}DeskLink 已安装')
d.text('Info',17,50,325,38,3,'可修复或卸载程序。卸载会保留机器列表与本机加密凭据。')
d.line('Rule',0,100,360,1)
fix=d.pushbutton('Repair',129,114,66,22,3,'修复','Uninstall')
fix.event('[REINSTALL]','ALL','1',1)
fix.event('[REINSTALLMODE]','vomus','1',2)
fix.event('EndDialog','Return','1',3)
rm=d.pushbutton('Uninstall',202,114,66,22,3,'卸载','Cancel')
rm.event('[REMOVE]','ALL','1',1)
rm.event('EndDialog','Return','1',2)
d.pushbutton('Cancel',275,114,66,22,3,'取消','Repair').event('EndDialog','Exit')
for k,title,msg in [('ExitDialog','操作完成','可从桌面或开始菜单打开已安装的“DeskLink”。'),('FatalError','安装未完成','请确认安装目录可写，关闭正在使用的 DeskLink 后重试。'),('UserExit','已取消','安装向导已退出。')]:
    d=m.Dialog(db,k,50,50,360,135,3,'DeskLink','Done','Done','Done')
    d.text('Title',17,15,328,24,3,'{\\Head}'+title)
    d.text('BodyText',17,50,328,34,3,msg)
    d.pushbutton('Done',275,100,66,22,3,'完成','Done').event('EndDialog','Return')
db.Commit()
del si,d,ok,rm,fix,browse,done,db
gc.collect()
dist=root/'dist'
dist.mkdir(parents=True,exist_ok=True)
shutil.copyfile(path,dist/'DeskLink-3.1.3-x64.msi')
print(path,path.stat().st_size)
