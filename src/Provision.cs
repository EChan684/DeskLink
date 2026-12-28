using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

public sealed class ProvisionPlan
{
    public bool NeedsInstall;
    public string Kind = "vnc";
    public int DesktopPort = 5900;
    public string InstallPackages = "";
    public string PkgManager = "";
    public string Summary = "";
}

public sealed class ProvisionResult
{
    public bool Success;
    public bool OpenAfter;
    public bool KeyAuthReady;
    public string Kind = "vnc";
    public int DesktopPort = 5900;
    public string Summary = "";
}

internal static class Provision
{
    internal static bool AutoOnFirstSave = true;

    internal static readonly string ProbeScript = string.Join("\n", new[]{
        "#!/bin/sh",
        "port_open() {",
        "  p=\"$1\"",
        "  if command -v ss >/dev/null 2>&1; then",
        "    ss -ltn 2>/dev/null | grep -q \":$p \" && return 0",
        "  elif command -v python3 >/dev/null 2>&1; then",
        "    python3 -c \"import socket,sys; s=socket.socket(); s.settimeout(0.3); r=s.connect_ex(('127.0.0.1',$p)); s.close(); sys.exit(0 if r==0 else 1)\" && return 0",
        "  fi",
        "  return 1",
        "}",
        "pkg=none",
        "command -v apt-get >/dev/null 2>&1 && pkg=apt",
        "if [ \"$pkg\" = none ] && command -v dnf >/dev/null 2>&1; then pkg=dnf; fi",
        "if [ \"$pkg\" = none ] && command -v yum >/dev/null 2>&1; then pkg=yum; fi",
        "echo \"PKG_MGR=$pkg\"",
        "legacy=0; [ -r \"$HOME/start_remote_desktop.sh\" ] && legacy=1",
        "echo \"HAS_LEGACY=$legacy\"",
        "vnc=0",
        "for p in 5900 5901 5902 5903 5904 5905 5906 5907 5908 5909; do",
        "  if port_open \"$p\"; then vnc=$p; break; fi",
        "done",
        "echo \"VNC_PORT=$vnc\"",
        "xrdp=0",
        "if port_open 3389; then xrdp=1; fi",
        "echo \"HAS_XRDP=$xrdp\"",
        "has_x11vnc=0; command -v x11vnc >/dev/null 2>&1 && has_x11vnc=1",
        "echo \"HAS_X11VNC=$has_x11vnc\"",
        "has_xephyr=0; command -v Xephyr >/dev/null 2>&1 && has_xephyr=1",
        "echo \"HAS_XEPHYR=$has_xephyr\"",
        "has_tvnc=0; (command -v vncserver >/dev/null 2>&1 || command -v Xtigervnc >/dev/null 2>&1) && has_tvnc=1",
        "echo \"HAS_TIGERVNC=$has_tvnc\"",
        "desk=\"\"",
        "for d in gnome-shell xfce4-session mate-session openbox-session openbox; do",
        "  if command -v \"$d\" >/dev/null 2>&1; then desk=\"$d\"; break; fi",
        "done",
        "echo \"DESKTOP=$desk\"",
        "auth=\"/run/user/$(id -u)/gdm/Xauthority\"",
        "[ -r \"$auth\" ] || auth=\"$HOME/.Xauthority\"",
        "has_xauth=0",
        "if [ -r \"$auth\" ]; then",
        "  if command -v xrandr >/dev/null 2>&1; then",
        "    DISPLAY=:0 XAUTHORITY=\"$auth\" xrandr --query >/dev/null 2>&1 && has_xauth=1",
        "  elif command -v xdpyinfo >/dev/null 2>&1; then",
        "    DISPLAY=:0 XAUTHORITY=\"$auth\" xdpyinfo >/dev/null 2>&1 && has_xauth=1",
        "  fi",
        "fi",
        "echo \"HAS_XAUTH=$has_xauth\"",
        "mon=-1",
        "if [ \"$has_xauth\" = 1 ] && command -v xrandr >/dev/null 2>&1; then",
        "  line=\"$(DISPLAY=:0 XAUTHORITY=\"$auth\" xrandr --listmonitors 2>/dev/null | head -n 1 || true)\"",
        "  case \"$line\" in Monitors:*) mon=\"${line#Monitors: }\";; esac",
        "fi",
        "echo \"MONITORS=$mon\"",
        "vp=0; [ -s \"$HOME/.vnc/passwd\" ] && vp=1",
        "echo \"HAS_VNCPASS=$vp\"",
        "sn=0; sudo -n true >/dev/null 2>&1 && sn=1",
        "echo \"SUDO_NOPASS=$sn\"",
        ""
    });

    internal static readonly string AutoStartScript = string.Join("\n", new[]{
        "#!/bin/sh",
        "set -eu",
        "",
        "port_open() {",
        "    p=\"$1\"",
        "    if command -v ss >/dev/null 2>&1; then",
        "        ss -ltn 2>/dev/null | grep -q \"127.0.0.1:$p \" && return 0",
        "        ss -ltn 2>/dev/null | grep -q \"0.0.0.0:$p \" && return 0",
        "    elif [ -r /proc/net/tcp ]; then",
        "        hx=\"$(printf '%04X' \"$p\")\"",
        "        grep -qiE \"^ *[0-9]+: (0100007F|00000000):$hx [0-9A-F:]+ 0A \" /proc/net/tcp && return 0",
        "    elif command -v python3 >/dev/null 2>&1; then",
        "        python3 -c \"import socket,sys; s=socket.socket(); s.settimeout(0.3); r=s.connect_ex(('127.0.0.1',$p)); s.close(); sys.exit(0 if r==0 else 1)\" && return 0",
        "    fi",
        "    return 1",
        "}",
        "",
        "if [ -r \"$HOME/start_remote_desktop.sh\" ]; then",
        "    exec sh \"$HOME/start_remote_desktop.sh\"",
        "fi",
        "",
        "# Reuse an already-running external local VNC server (let Mode 2 self-heal our Xtigervnc :1)",
        "for p in 5900 5901 5902 5903 5904 5905 5906 5907 5908 5909; do",
        "    if port_open \"$p\"; then",
        "        if [ \"$p\" = 5901 ] && command -v Xtigervnc >/dev/null 2>&1 && pgrep -u \"$(id -u)\" -f '[X]tigervnc :1' >/dev/null 2>&1; then",
        "            continue",
        "        fi",
        "        echo \"VNC_READY\"",
        "        exit 0",
        "    fi",
        "done",
        "",
        "mkdir -p \"$HOME/.cache\"",
        "",
        "pick_desktop() {",
        "    for d in gnome-shell xfce4-session mate-session openbox-session openbox; do",
        "        if command -v \"$d\" >/dev/null 2>&1; then",
        "            printf '%s' \"$d\"",
        "            return 0",
        "        fi",
        "    done",
        "    return 1",
        "}",
        "",
        "pick_tvnc_desktop() {",
        "    for d in xfce4-session mate-session openbox-session openbox gnome-shell; do",
        "        if command -v \"$d\" >/dev/null 2>&1; then",
        "            printf '%s' \"$d\"",
        "            return 0",
        "        fi",
        "    done",
        "    return 1",
        "}",
        "",
        "AUTH_FILE=\"/run/user/$(id -u)/gdm/Xauthority\"",
        "if [ ! -r \"$AUTH_FILE\" ]; then AUTH_FILE=\"$HOME/.Xauthority\"; fi",
        "",
        "# Mode 1: x11vnc on :0 (validated live Xauthority), or auto virtual desktop :1 via Xephyr when headless",
        "if command -v x11vnc >/dev/null 2>&1 && [ -r \"$AUTH_FILE\" ] && DISPLAY=:0 XAUTHORITY=\"$AUTH_FILE\" xrandr --query >/dev/null 2>&1; then",
        "    DISPLAY=:0 XAUTHORITY=\"$AUTH_FILE\" xset dpms force on >/dev/null 2>&1 || true",
        "    DISPLAY=:0 XAUTHORITY=\"$AUTH_FILE\" xset s reset >/dev/null 2>&1 || true",
        "    TARGET_DISPLAY=:0",
        "    TARGET_AUTH=\"$AUTH_FILE\"",
        "    if command -v xrandr >/dev/null 2>&1; then",
        "        MONITORS=\"$(DISPLAY=:0 XAUTHORITY=\"$AUTH_FILE\" xrandr --listmonitors 2>/dev/null || true)\"",
        "        if printf '%s\\n' \"$MONITORS\" | grep -q '^Monitors: 0$'; then",
        "            DESK=\"$(pick_desktop || true)\"",
        "            if command -v Xephyr >/dev/null 2>&1 && [ -n \"$DESK\" ]; then",
        "                GEOM=\"${REBOT_GEOM:-1920x1080}\"",
        "                VAUTH=\"$HOME/.cache/rebot-xephyr.auth\"",
        "                if ! pgrep -u \"$(id -u)\" -f '[X]ephyr :1 ' >/dev/null 2>&1; then",
        "                    COOKIE=\"$(mcookie 2>/dev/null || python3 -c 'import secrets; print(secrets.token_hex(16))')\"",
        "                    rm -f \"$VAUTH\"",
        "                    touch \"$VAUTH\"",
        "                    chmod 600 \"$VAUTH\"",
        "                    xauth -f \"$VAUTH\" add :1 . \"$COOKIE\"",
        "                    nohup env DISPLAY=:0 XAUTHORITY=\"$AUTH_FILE\" Xephyr :1 -screen \"$GEOM\" -auth \"$VAUTH\" -nolisten tcp -noreset >\"$HOME/.cache/rebot-xephyr.log\" 2>&1 </dev/null &",
        "                    echo \"$!\" >\"$HOME/.cache/rebot-xephyr.pid\"",
        "                    i=0",
        "                    while [ \"$i\" -lt 20 ]; do",
        "                        DISPLAY=:1 XAUTHORITY=\"$VAUTH\" xrandr --query >/dev/null 2>&1 && break",
        "                        i=$((i + 1))",
        "                        sleep 0.5",
        "                    done",
        "                fi",
        "                GSPID=\"$(cat \"$HOME/.cache/rebot-gs.pid\" 2>/dev/null || true)\"",
        "                if [ -z \"$GSPID\" ] || ! kill -0 \"$GSPID\" 2>/dev/null; then",
        "                    RT=\"/tmp/rebot-runtime-$(id -u)\"",
        "                    mkdir -p \"$RT\"",
        "                    chmod 700 \"$RT\"",
        "                    if [ \"$DESK\" = gnome-shell ]; then",
        "                        nohup env -u WAYLAND_DISPLAY XDG_RUNTIME_DIR=\"$RT\" DISPLAY=:1 XAUTHORITY=\"$VAUTH\" XDG_SESSION_TYPE=x11 GNOME_SHELL_SESSION_MODE=ubuntu XDG_CURRENT_DESKTOP=ubuntu:GNOME DESKTOP_SESSION=ubuntu LIBGL_ALWAYS_SOFTWARE=1 dbus-run-session -- gnome-shell --x11 --sm-disable >\"$HOME/.cache/rebot-gs.log\" 2>&1 </dev/null &",
        "                    else",
        "                        nohup env -u WAYLAND_DISPLAY XDG_RUNTIME_DIR=\"$RT\" DISPLAY=:1 XAUTHORITY=\"$VAUTH\" XDG_SESSION_TYPE=x11 dbus-run-session -- \"$DESK\" >\"$HOME/.cache/rebot-gs.log\" 2>&1 </dev/null &",
        "                    fi",
        "                    echo \"$!\" >\"$HOME/.cache/rebot-gs.pid\"",
        "                    sleep 3",
        "                fi",
        "                DISPLAY=:1 XAUTHORITY=\"$VAUTH\" xrandr -s \"$GEOM\" >/dev/null 2>&1 || true",
        "                TARGET_DISPLAY=:1",
        "                TARGET_AUTH=\"$VAUTH\"",
        "            fi",
        "        fi",
        "    fi",
        "    if pgrep -u \"$(id -u)\" -f '[x]11vnc.*-rfbport 5900' >/dev/null 2>&1; then",
        "        CUR_LINE=\"$(pgrep -u \"$(id -u)\" -af '[x]11vnc.*-rfbport 5900' || true)\"",
        "        case \"$CUR_LINE\" in",
        "            *\"-display $TARGET_DISPLAY \"*\"-xrandr resize\"*) ;;",
        "            *) pkill -u \"$(id -u)\" -f '[x]11vnc.*-rfbport 5900' >/dev/null 2>&1 || true; sleep 1 ;;",
        "        esac",
        "    fi",
        "    if ! pgrep -u \"$(id -u)\" -f '[x]11vnc.*-rfbport 5900' >/dev/null 2>&1; then",
        "        if [ -s \"$HOME/.vnc/passwd\" ]; then",
        "            nohup x11vnc -display \"$TARGET_DISPLAY\" -auth \"$TARGET_AUTH\" -rfbport 5900 -localhost -no6 -rfbauth \"$HOME/.vnc/passwd\" -forever -shared -repeat -noxdamage -xrandr resize -o \"$HOME/.cache/rebot-x11vnc.log\" >/tmp/rebot-x11vnc-start.log 2>&1 </dev/null &",
        "        else",
        "            nohup x11vnc -display \"$TARGET_DISPLAY\" -auth \"$TARGET_AUTH\" -rfbport 5900 -localhost -no6 -nopw -forever -shared -repeat -noxdamage -xrandr resize -o \"$HOME/.cache/rebot-x11vnc.log\" >/tmp/rebot-x11vnc-start.log 2>&1 </dev/null &",
        "        fi",
        "    fi",
        "    count=0",
        "    while ! port_open 5900; do",
        "        count=$((count + 1))",
        "        [ \"$count\" -ge 20 ] && { echo \"VNC 启动失败\"; exit 1; }",
        "        sleep 1",
        "    done",
        "    echo \"VNC_READY\"",
        "    exit 0",
        "fi",
        "",
        "# Helper: detect Docker seccomp blocking close_range() with EPERM (breaks GLib g_spawn in Ubuntu 22.04+)",
        "close_range_blocked() {",
        "    [ \"$(uname -m)\" = x86_64 ] || return 1",
        "    command -v python3 >/dev/null 2>&1 || return 1",
        "    python3 -c 'import ctypes; l=ctypes.CDLL(None,use_errno=True); r=l.syscall(436,100,101,0); raise SystemExit(0 if (r==-1 and ctypes.get_errno()==1) else 1)' >/dev/null 2>&1",
        "}",
        "",
        "ensure_close_range_fix() {",
        "    close_range_blocked || return 0",
        "    SO=\"$HOME/.config/rebot-remote-desktop/fix_close_range.so\"",
        "    if [ ! -s \"$SO\" ]; then",
        "        CC=\"$(command -v cc || command -v gcc || true)\"",
        "        if [ -n \"$CC\" ]; then",
        "            mkdir -p \"$HOME/.config/rebot-remote-desktop\"",
        "            SRC=\"/tmp/rebot_cr_fix_$$.c\"",
        "            cat <<'REBOT_EOF' > \"$SRC\"",
        "#define _GNU_SOURCE",
        "#include <dlfcn.h>",
        "#include <errno.h>",
        "#include <stdarg.h>",
        "#include <sys/syscall.h>",
        "int close_range(unsigned int first, unsigned int last, int flags) {",
        "    (void)first; (void)last; (void)flags;",
        "    errno = ENOSYS;",
        "    return -1;",
        "}",
        "#ifdef SYS_close_range",
        "long syscall(long number, ...) {",
        "    static long (*real_syscall)(long, ...) = 0;",
        "    if (!real_syscall) real_syscall = (long (*)(long, ...))dlsym(RTLD_NEXT, \"syscall\");",
        "    if (number == SYS_close_range) {",
        "        errno = ENOSYS;",
        "        return -1;",
        "    }",
        "    va_list ap;",
        "    va_start(ap, number);",
        "    long a1 = va_arg(ap, long);",
        "    long a2 = va_arg(ap, long);",
        "    long a3 = va_arg(ap, long);",
        "    long a4 = va_arg(ap, long);",
        "    long a5 = va_arg(ap, long);",
        "    long a6 = va_arg(ap, long);",
        "    va_end(ap);",
        "    return real_syscall(number, a1, a2, a3, a4, a5, a6);",
        "}",
        "#endif",
        "REBOT_EOF",
        "            \"$CC\" -shared -fPIC -O2 -o \"$SO\" \"$SRC\" -ldl >/dev/null 2>&1 || true",
        "            rm -f \"$SRC\"",
        "        fi",
        "    fi",
        "    [ -s \"$SO\" ] && printf '%s' \"$SO\"",
        "}",
        "",
        "# Mode 2: TigerVNC standalone server (:1 -> 5901, container-friendly)",
        "if command -v Xtigervnc >/dev/null 2>&1 || command -v vncserver >/dev/null 2>&1; then",
        "    export USER=\"$(id -un)\"",
        "    GEOM=\"${REBOT_GEOM:-1920x1080}\"",
        "    mkdir -p \"$HOME/.vnc\"",
        "    DESK=\"$(pick_tvnc_desktop || echo xterm)\"",
        "    CR_FIX=\"$(ensure_close_range_fix || true)\"",
        "    PRELOAD_VAL=\"$CR_FIX\"",
        "    if [ -n \"$CR_FIX\" ] && [ -n \"${LD_PRELOAD:-}\" ]; then PRELOAD_VAL=\"$CR_FIX:$LD_PRELOAD\"; fi",
        "    if [ ! -x \"$HOME/.vnc/xstartup\" ] || { [ -n \"$CR_FIX\" ] && ! grep -q 'fix_close_range.so' \"$HOME/.vnc/xstartup\" 2>/dev/null; }; then",
        "        {",
        "            echo '#!/bin/sh'",
        "            echo 'unset SESSION_MANAGER'",
        "            echo 'unset DBUS_SESSION_BUS_ADDRESS'",
        "            [ -n \"$CR_FIX\" ] && printf 'export LD_PRELOAD=\"%s\"\\n' \"$CR_FIX\"",
        "            printf 'exec dbus-run-session -- %s\\n' \"$DESK\"",
        "        } >\"$HOME/.vnc/xstartup\"",
        "        chmod 700 \"$HOME/.vnc/xstartup\"",
        "    fi",
        "    if ! port_open 5901; then",
        "        if command -v Xtigervnc >/dev/null 2>&1; then",
        "            rm -f /tmp/.X1-lock /tmp/.X11-unix/X1 2>/dev/null || true",
        "            nohup Xtigervnc :1 -localhost -rfbport 5901 -geometry \"$GEOM\" -depth 24 -SecurityTypes None -BlacklistTimeout=0 -BlacklistThreshold=1000000 >\"$HOME/.cache/rebot-xtigervnc.log\" 2>&1 </dev/null &",
        "            i=0",
        "            while ! port_open 5901 && [ \"$i\" -lt 20 ]; do i=$((i + 1)); sleep 0.5; done",
        "        else",
        "            vncserver :1 -localhost yes -geometry \"$GEOM\" -depth 24 -SecurityTypes None >/dev/null 2>&1 || vncserver :1 -localhost yes -geometry \"$GEOM\" -depth 24 >/dev/null 2>&1 || true",
        "        fi",
        "    else",
        "        DISPLAY=:1 xrandr -s \"$GEOM\" >/dev/null 2>&1 || true",
        "    fi",
        "    if command -v Xtigervnc >/dev/null 2>&1; then",
        "        RT=\"/tmp/rebot-runtime-$(id -u)\"; mkdir -p \"$RT\"; chmod 700 \"$RT\"",
        "        DPID=\"$(cat \"$HOME/.cache/rebot-tvnc-desk.pid\" 2>/dev/null || true)\"",
        "        NEED_DESK=0",
        "        if [ -z \"$DPID\" ] || ! kill -0 \"$DPID\" 2>/dev/null; then",
        "            NEED_DESK=1",
        "        elif [ \"$DESK\" = xfce4-session ] && ! pgrep -u \"$(id -u)\" -x xfwm4 >/dev/null 2>&1 && ! pgrep -u \"$(id -u)\" -x xfce4-panel >/dev/null 2>&1; then",
        "            kill \"$DPID\" 2>/dev/null || true",
        "            sleep 1",
        "            NEED_DESK=1",
        "        fi",
        "        if [ \"$NEED_DESK\" = 1 ]; then",
        "            if [ \"$DESK\" = gnome-shell ]; then",
        "                if [ -n \"$PRELOAD_VAL\" ]; then",
        "                    nohup env -u SESSION_MANAGER -u DBUS_SESSION_BUS_ADDRESS -u WAYLAND_DISPLAY LD_PRELOAD=\"$PRELOAD_VAL\" XDG_RUNTIME_DIR=\"$RT\" DISPLAY=:1 XDG_SESSION_TYPE=x11 GNOME_SHELL_SESSION_MODE=ubuntu XDG_CURRENT_DESKTOP=ubuntu:GNOME DESKTOP_SESSION=ubuntu LIBGL_ALWAYS_SOFTWARE=1 dbus-run-session -- gnome-shell --x11 --sm-disable >\"$HOME/.cache/rebot-tvnc-desk.log\" 2>&1 </dev/null &",
        "                else",
        "                    nohup env -u SESSION_MANAGER -u DBUS_SESSION_BUS_ADDRESS -u WAYLAND_DISPLAY XDG_RUNTIME_DIR=\"$RT\" DISPLAY=:1 XDG_SESSION_TYPE=x11 GNOME_SHELL_SESSION_MODE=ubuntu XDG_CURRENT_DESKTOP=ubuntu:GNOME DESKTOP_SESSION=ubuntu LIBGL_ALWAYS_SOFTWARE=1 dbus-run-session -- gnome-shell --x11 --sm-disable >\"$HOME/.cache/rebot-tvnc-desk.log\" 2>&1 </dev/null &",
        "                fi",
        "            elif [ \"$DESK\" = xfce4-session ] && [ -z \"$CR_FIX\" ] && close_range_blocked; then",
        "                nohup env -u SESSION_MANAGER -u DBUS_SESSION_BUS_ADDRESS -u WAYLAND_DISPLAY XDG_RUNTIME_DIR=\"$RT\" DISPLAY=:1 XDG_SESSION_TYPE=x11 dbus-run-session -- sh -c 'xfwm4 & xfsettingsd & xfce4-panel & xfdesktop & wait' >\"$HOME/.cache/rebot-tvnc-desk.log\" 2>&1 </dev/null &",
        "            else",
        "                if [ -n \"$PRELOAD_VAL\" ]; then",
        "                    nohup env -u SESSION_MANAGER -u DBUS_SESSION_BUS_ADDRESS -u WAYLAND_DISPLAY LD_PRELOAD=\"$PRELOAD_VAL\" XDG_RUNTIME_DIR=\"$RT\" DISPLAY=:1 XDG_SESSION_TYPE=x11 dbus-run-session -- \"$DESK\" >\"$HOME/.cache/rebot-tvnc-desk.log\" 2>&1 </dev/null &",
        "                else",
        "                    nohup env -u SESSION_MANAGER -u DBUS_SESSION_BUS_ADDRESS -u WAYLAND_DISPLAY XDG_RUNTIME_DIR=\"$RT\" DISPLAY=:1 XDG_SESSION_TYPE=x11 dbus-run-session -- \"$DESK\" >\"$HOME/.cache/rebot-tvnc-desk.log\" 2>&1 </dev/null &",
        "                fi",
        "            fi",
        "            echo \"$!\" >\"$HOME/.cache/rebot-tvnc-desk.pid\"",
        "            sleep 3",
        "        fi",
        "    fi",
        "    count=0",
        "    while ! port_open 5901; do",
        "        count=$((count + 1))",
        "        [ \"$count\" -ge 20 ] && { echo \"TigerVNC 启动失败，请查看 ~/.cache/rebot-xtigervnc.log\"; exit 1; }",
        "        sleep 1",
        "    done",
        "    echo \"VNC_READY\"",
        "    exit 0",
        "fi",
        "",
        "echo \"REBOT_NO_DESKTOP\"",
        "exit 1",
        ""
    });

    internal static Dictionary<string, string> ParseKv(string output)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(output)) return map;
        foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            int idx = raw.IndexOf('=');
            if (idx <= 0) continue;
            string k = raw.Substring(0, idx).Trim();
            string v = raw.Substring(idx + 1).Trim();
            if (k.Length > 0 && k.All(c => (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_'))
                map[k] = v;
        }
        return map;
    }

    static string GetKv(Dictionary<string, string> m, string key, string fallback)
    {
        string v;
        return m.TryGetValue(key, out v) ? v : fallback;
    }

    static int GetInt(Dictionary<string, string> m, string key, int fallback)
    {
        int n;
        return int.TryParse(GetKv(m, key, ""), out n) ? n : fallback;
    }

    internal static ProvisionPlan Analyze(string probeOutput)
    {
        var kv = ParseKv(probeOutput);
        string pkg = GetKv(kv, "PKG_MGR", "apt");
        bool hasLegacy = GetInt(kv, "HAS_LEGACY", 0) == 1;
        int vncPort = GetInt(kv, "VNC_PORT", 0);
        bool hasXrdp = GetInt(kv, "HAS_XRDP", 0) == 1;
        bool hasX11vnc = GetInt(kv, "HAS_X11VNC", 0) == 1;
        bool hasXephyr = GetInt(kv, "HAS_XEPHYR", 0) == 1;
        bool hasTvnc = GetInt(kv, "HAS_TIGERVNC", 0) == 1;
        bool hasXauth = GetInt(kv, "HAS_XAUTH", 0) == 1;
        int monitors = GetInt(kv, "MONITORS", -1);
        string desktop = GetKv(kv, "DESKTOP", "");

        if (hasLegacy)
            return new ProvisionPlan { NeedsInstall = false, Kind = "vnc", DesktopPort = 5900, PkgManager = pkg, Summary = "检测到已有训练机启动脚本，无需安装系统软件包。" };
        if (vncPort >= 5900 && vncPort <= 5909)
            return new ProvisionPlan { NeedsInstall = false, Kind = "vnc", DesktopPort = vncPort, PkgManager = pkg, Summary = "检测到运行中的 VNC 服务（端口 " + vncPort + "），无需安装。" };
        if (hasXrdp)
            return new ProvisionPlan { NeedsInstall = false, Kind = "rdp", DesktopPort = 3389, PkgManager = pkg, Summary = "检测到已启用的 xrdp 服务（端口 3389），无需安装。" };
        if (hasX11vnc && hasXauth && (monitors >= 1 || (hasXephyr && desktop != "")))
            return new ProvisionPlan { NeedsInstall = false, Kind = "vnc", DesktopPort = 5900, PkgManager = pkg, Summary = "检测到可用的 x11vnc 与" + (monitors >= 1 ? "显示输出" : " Xephyr 虚拟桌面") + "，无需 sudo 安装。" };
        if (hasTvnc && desktop != "")
            return new ProvisionPlan { NeedsInstall = false, Kind = "vnc", DesktopPort = 5901, PkgManager = pkg, Summary = "检测到可用的 TigerVNC 与桌面环境（" + desktop + "），无需 sudo 安装。" };

        if (desktop != "" && hasXauth)
        {
            string pkgs = pkg == "apt"
                ? "x11vnc xserver-xephyr x11-xserver-utils xauth"
                : "x11vnc xorg-x11-server-Xephyr";
            return new ProvisionPlan { NeedsInstall = true, Kind = "vnc", DesktopPort = 5900, PkgManager = pkg, InstallPackages = pkgs, Summary = "检测到桌面环境，需补齐缺失组件：" + pkgs };
        }
        else if (desktop != "")
        {
            string pkgs = pkg == "apt"
                ? "tigervnc-standalone-server dbus-x11"
                : "tigervnc-server";
            return new ProvisionPlan { NeedsInstall = true, Kind = "vnc", DesktopPort = 5901, PkgManager = pkg, InstallPackages = pkgs, Summary = "检测到预装桌面（" + desktop + "），只需补齐 VNC 服务：" + pkgs };
        }
        else
        {
            string pkgs = pkg == "apt"
                ? "tigervnc-standalone-server xfce4 xfce4-terminal dbus-x11"
                : "tigervnc-server xfce4-session xfce4-terminal";
            return new ProvisionPlan { NeedsInstall = true, Kind = "vnc", DesktopPort = 5901, PkgManager = pkg, InstallPackages = pkgs, Summary = "未检测到可用图形桌面，需按需安装轻量桌面：" + pkgs };
        }
    }

    static string ToBase64(string text)
    {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n")));
    }

    internal static string GzipBase64(string text)
    {
        byte[] raw = Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n"));
        using (var ms = new MemoryStream())
        {
            using (var gz = new GZipStream(ms, CompressionMode.Compress, true))
                gz.Write(raw, 0, raw.Length);
            return Convert.ToBase64String(ms.ToArray());
        }
    }

    static string Quote(string s)
    {
        if (s.Length > 0 && s.IndexOfAny(new[] { ' ', '\t', '\r', '\n', '"' }) < 0) return s;
        var b = new StringBuilder("\""); int slashes = 0;
        foreach (var c in s)
        {
            if (c == '\\') { slashes++; continue; }
            b.Append('\\', c == '"' ? 2 * slashes + 1 : slashes); slashes = 0; b.Append(c);
        }
        return b.Append('\\', 2 * slashes).Append('"').ToString();
    }

    internal static List<string> BuildSshBaseArgs(Machine m, bool batch)
    {
        var a = new List<string> { "-a", "-o", "ConnectTimeout=10", "-o", "StrictHostKeyChecking=" + (batch ? "yes" : "accept-new") };
        if (batch) a.AddRange(new[] { "-o", "BatchMode=yes" });
        if (m.Port > 0) a.AddRange(new[] { "-p", m.Port.ToString() });
        if (m.User != "") a.AddRange(new[] { "-l", m.User });
        if (m.Key != "") a.AddRange(new[] { "-i", m.Key, "-o", "IdentitiesOnly=yes" });
        if (m.Jump != "") a.AddRange(new[] { "-J", m.Jump });
        return a;
    }

    static int RunAskPassSsh(Machine m, string remoteCmd, out string stdout, out string stderr, Action<string> onLine, CancellationToken cancel)
    {
        var args = BuildSshBaseArgs(m, false);
        args.Add("-T");
        args.Add(m.Host);
        args.Add(remoteCmd);
        var si = new ProcessStartInfo(Session.Ssh, string.Join(" ", args.Select(Quote)))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory
        };
        if (Vault.Has(m.Id)) Vault.AttachAskPass(si, m.Id);
        var outSb = new StringBuilder();
        var errSb = new StringBuilder();
        using (var p = new Process { StartInfo = si })
        using (cancel.Register(() => { try { if (!p.HasExited) p.Kill(); } catch { } }))
        {
            p.OutputDataReceived += (s, e) => { if (e.Data != null) { lock (outSb) outSb.AppendLine(e.Data); if (onLine != null) onLine(e.Data); } };
            p.ErrorDataReceived += (s, e) => { if (e.Data != null) { lock (errSb) errSb.AppendLine(e.Data); if (onLine != null && e.Data.Trim() != "") onLine(e.Data); } };
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            p.WaitForExit();
            stdout = outSb.ToString();
            stderr = errSb.ToString();
            return p.ExitCode;
        }
    }

    static int RunSilentSsh(Machine m, string remoteCmd, out string stdout, out string stderr, CancellationToken cancel)
    {
        var args = BuildSshBaseArgs(m, true);
        args.Add("-T");
        args.Add(m.Host);
        args.Add(remoteCmd);
        var si = new ProcessStartInfo(Session.Ssh, string.Join(" ", args.Select(Quote)))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory
        };
        using (var p = Process.Start(si))
        using (cancel.Register(() => { try { if (!p.HasExited) p.Kill(); } catch { } }))
        {
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            p.WaitForExit();
            stdout = outTask.Result;
            stderr = errTask.Result;
            return p.ExitCode;
        }
    }

    static string BuildDeployCommand()
    {
        string autoGz = GzipBase64(AutoStartScript);
        string recvGz = GzipBase64(Transfer.ReceiverScript);
        return "mkdir -p \"$HOME/.config/rebot-remote-desktop\" && " +
               "printf '%s' '" + autoGz + "' | base64 -d | gzip -dc > \"$HOME/.config/rebot-remote-desktop/auto_start.sh\" && " +
               "chmod 700 \"$HOME/.config/rebot-remote-desktop/auto_start.sh\" && " +
               "sh -n \"$HOME/.config/rebot-remote-desktop/auto_start.sh\" && " +
               "printf '%s' '" + recvGz + "' | base64 -d | gzip -dc > \"$HOME/.config/rebot-remote-desktop/recv.py\" && " +
               "chmod 700 \"$HOME/.config/rebot-remote-desktop/recv.py\" && " +
               "(command -v python3 >/dev/null 2>&1 && python3 -m py_compile \"$HOME/.config/rebot-remote-desktop/recv.py\" || true) && " +
               "echo DEPLOY_OK";
    }

    internal static string ReadLocalPubKey()
    {
        try
        {
            string sshDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
            foreach (string name in new[] { "id_ed25519.pub", "id_rsa.pub" })
            {
                string p = Path.Combine(sshDir, name);
                if (File.Exists(p))
                {
                    string line = File.ReadAllText(p, Encoding.UTF8).Trim();
                    if (line.Length > 20 && line.IndexOfAny(new[] { '\r', '\n' }) < 0 && line.StartsWith("ssh-"))
                        return line;
                }
            }
        }
        catch { }
        return "";
    }

    internal static string BuildInteractiveSetupScript(ProvisionPlan planHint)
    {
        string autoGz = GzipBase64(AutoStartScript);
        string recvGz = GzipBase64(Transfer.ReceiverScript);
        string probeGz = GzipBase64(ProbeScript);
        string pubKey = ReadLocalPubKey();
        var sb = new StringBuilder();
        sb.Append("#!/bin/sh\n");
        sb.Append("set -eu\n");
        sb.Append("echo '=== 远端图形环境自适应探测与增量部署 ==='\n");
        sb.Append("mkdir -p \"$HOME/.config/rebot-remote-desktop\"\n");
        sb.Append("SUDO=\"\"; [ \"$(id -u)\" -ne 0 ] && SUDO=\"sudo\"\n");
        if (pubKey != "")
        {
            string pubB64 = ToBase64(pubKey + "\n");
            sb.Append("echo 'REBOT_STEP3_PCT:10:正在写入 SSH 免密公钥'\n");
            sb.Append("PUB_LINE=\"$(printf '%s' '").Append(pubB64).Append("' | base64 -d)\"\n");
            sb.Append("mkdir -p \"$HOME/.ssh\" && chmod 700 \"$HOME/.ssh\" && touch \"$HOME/.ssh/authorized_keys\" && chmod 600 \"$HOME/.ssh/authorized_keys\"\n");
            sb.Append("if ! grep -qxF \"$PUB_LINE\" \"$HOME/.ssh/authorized_keys\" 2>/dev/null; then printf '%s\\n' \"$PUB_LINE\" >> \"$HOME/.ssh/authorized_keys\"; echo '[免密] 已写入本机 SSH 公钥，后续连接与多通道传文件无需密码。'; fi\n");
        }
        sb.Append("PROBE_OUT=\"$(printf '%s' '").Append(probeGz).Append("' | base64 -d | gzip -dc | sh)\"\n");
        sb.Append("printf '%s\\n' \"$PROBE_OUT\"\n");
        sb.Append("PKG_MGR=\"$(printf '%s\\n' \"$PROBE_OUT\" | sed -n 's/^PKG_MGR=//p' | head -n 1)\"\n");
        sb.Append("HAS_LEGACY=\"$(printf '%s\\n' \"$PROBE_OUT\" | sed -n 's/^HAS_LEGACY=//p' | head -n 1)\"\n");
        sb.Append("VNC_PORT=\"$(printf '%s\\n' \"$PROBE_OUT\" | sed -n 's/^VNC_PORT=//p' | head -n 1)\"\n");
        sb.Append("HAS_XRDP=\"$(printf '%s\\n' \"$PROBE_OUT\" | sed -n 's/^HAS_XRDP=//p' | head -n 1)\"\n");
        sb.Append("HAS_X11VNC=\"$(printf '%s\\n' \"$PROBE_OUT\" | sed -n 's/^HAS_X11VNC=//p' | head -n 1)\"\n");
        sb.Append("HAS_XEPHYR=\"$(printf '%s\\n' \"$PROBE_OUT\" | sed -n 's/^HAS_XEPHYR=//p' | head -n 1)\"\n");
        sb.Append("HAS_TIGERVNC=\"$(printf '%s\\n' \"$PROBE_OUT\" | sed -n 's/^HAS_TIGERVNC=//p' | head -n 1)\"\n");
        sb.Append("HAS_XAUTH=\"$(printf '%s\\n' \"$PROBE_OUT\" | sed -n 's/^HAS_XAUTH=//p' | head -n 1)\"\n");
        sb.Append("MONITORS=\"$(printf '%s\\n' \"$PROBE_OUT\" | sed -n 's/^MONITORS=//p' | head -n 1)\"\n");
        sb.Append("DESKTOP=\"$(printf '%s\\n' \"$PROBE_OUT\" | sed -n 's/^DESKTOP=//p' | head -n 1)\"\n");
        sb.Append("KIND=vnc; PORT=5900; NEED_INSTALL=0; PKGS=\"\"\n");
        sb.Append("if [ \"$HAS_LEGACY\" = 1 ]; then\n");
        sb.Append("  echo '[检测] 已有训练机启动脚本，无需安装软件。'\n");
        sb.Append("elif [ \"${VNC_PORT:-0}\" -ge 5900 ] 2>/dev/null && [ \"${VNC_PORT:-0}\" -le 5909 ] 2>/dev/null; then\n");
        sb.Append("  PORT=\"$VNC_PORT\"; echo \"[检测] 已有运行中的 VNC 服务 ($PORT)，无需安装软件。\"\n");
        sb.Append("elif [ \"$HAS_XRDP\" = 1 ]; then\n");
        sb.Append("  KIND=rdp; PORT=3389; echo '[检测] 已有 xrdp 服务 (3389)，无需安装软件。'\n");
        sb.Append("elif [ \"$HAS_X11VNC\" = 1 ] && [ \"$HAS_XAUTH\" = 1 ] && { [ \"${MONITORS:-0}\" -ge 1 ] 2>/dev/null || { [ \"$HAS_XEPHYR\" = 1 ] && [ -n \"$DESKTOP\" ]; }; }; then\n");
        sb.Append("  echo '[检测] 已有可用 x11vnc 与桌面显示组件，无需安装软件。'\n");
        sb.Append("elif [ \"$HAS_TIGERVNC\" = 1 ] && [ -n \"$DESKTOP\" ]; then\n");
        sb.Append("  PORT=5901; echo '[检测] 已有 TigerVNC 与桌面环境，无需安装软件。'\n");
        sb.Append("else\n");
        sb.Append("  NEED_INSTALL=1\n");
        sb.Append("  if [ -n \"$DESKTOP\" ] && [ \"$HAS_XAUTH\" = 1 ]; then\n");
        sb.Append("    PORT=5900\n");
        sb.Append("    if [ \"$PKG_MGR\" = apt ]; then PKGS='x11vnc xserver-xephyr x11-xserver-utils xauth'; else PKGS='x11vnc xorg-x11-server-Xephyr'; fi\n");
        sb.Append("  elif [ -n \"$DESKTOP\" ]; then\n");
        sb.Append("    PORT=5901\n");
        sb.Append("    if [ \"$PKG_MGR\" = apt ]; then PKGS='tigervnc-standalone-server dbus-x11'; else PKGS='tigervnc-server'; fi\n");
        sb.Append("  else\n");
        sb.Append("    PORT=5901\n");
        sb.Append("    if [ \"$PKG_MGR\" = apt ]; then PKGS='tigervnc-standalone-server xfce4 xfce4-terminal dbus-x11'; else PKGS='tigervnc-server xfce4-session xfce4-terminal'; fi\n");
        sb.Append("  fi\n");
        sb.Append("fi\n");
        sb.Append("if [ \"$NEED_INSTALL\" = 1 ]; then\n");
        sb.Append("  echo \"[安装] 需要补齐组件：$PKGS\"\n");
        sb.Append("  echo 'REBOT_STEP3_PCT:20:正在更新软件源索引'\n");
        sb.Append("  if [ \"$PKG_MGR\" = apt ]; then\n");
        sb.Append("    [ -d /tmp ] && $SUDO chmod 1777 /tmp 2>/dev/null || true\n");
        sb.Append("    [ -d /var/tmp ] && $SUDO chmod 1777 /var/tmp 2>/dev/null || true\n");
        sb.Append("    if ! { $SUDO apt-get update && echo 'REBOT_STEP3_PCT:32:正在下载并安装缺失组件' && $SUDO env DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends $PKGS; }; then\n");
        sb.Append("      CODENAME=\"$(. /etc/os-release 2>/dev/null && printf '%s' \"${VERSION_CODENAME:-}\")\"\n");
        sb.Append("      if [ -n \"$CODENAME\" ] && grep -qi '^ID=ubuntu' /etc/os-release 2>/dev/null; then\n");
        sb.Append("        echo '[镜像回退] 默认源拉取失败，临时改用阿里云 Ubuntu 镜像重试…'\n");
        sb.Append("        echo 'REBOT_STEP3_PCT:25:切换至阿里云镜像源重试'\n");
        sb.Append("        TMP_SRC=\"/tmp/rebot-apt-fallback.list\"\n");
        sb.Append("        printf 'deb http://mirrors.aliyun.com/ubuntu/ %s main restricted universe multiverse\\ndeb http://mirrors.aliyun.com/ubuntu/ %s-updates main restricted universe multiverse\\ndeb http://mirrors.aliyun.com/ubuntu/ %s-security main restricted universe multiverse\\n' \"$CODENAME\" \"$CODENAME\" \"$CODENAME\" > \"$TMP_SRC\"\n");
        sb.Append("        $SUDO apt-get -o Dir::Etc::sourcelist=\"$TMP_SRC\" -o Dir::Etc::sourceparts=- update && echo 'REBOT_STEP3_PCT:32:正在从阿里云镜像下载组件' && $SUDO env DEBIAN_FRONTEND=noninteractive apt-get -o Dir::Etc::sourcelist=\"$TMP_SRC\" -o Dir::Etc::sourceparts=- install -y --no-install-recommends $PKGS || { rm -f \"$TMP_SRC\"; exit 1; }\n");
        sb.Append("        rm -f \"$TMP_SRC\"\n");
        sb.Append("      elif [ -n \"$CODENAME\" ] && grep -qi '^ID=debian' /etc/os-release 2>/dev/null; then\n");
        sb.Append("        echo '[镜像回退] 默认源拉取失败，临时改用阿里云 Debian 镜像重试…'\n");
        sb.Append("        echo 'REBOT_STEP3_PCT:25:切换至阿里云镜像源重试'\n");
        sb.Append("        TMP_SRC=\"/tmp/rebot-apt-fallback.list\"\n");
        sb.Append("        printf 'deb http://mirrors.aliyun.com/debian/ %s main contrib non-free\\ndeb http://mirrors.aliyun.com/debian/ %s-updates main contrib non-free\\ndeb http://mirrors.aliyun.com/debian-security %s-security main contrib non-free\\n' \"$CODENAME\" \"$CODENAME\" \"$CODENAME\" > \"$TMP_SRC\"\n");
        sb.Append("        $SUDO apt-get -o Dir::Etc::sourcelist=\"$TMP_SRC\" -o Dir::Etc::sourceparts=- update && echo 'REBOT_STEP3_PCT:32:正在从阿里云镜像下载组件' && $SUDO env DEBIAN_FRONTEND=noninteractive apt-get -o Dir::Etc::sourcelist=\"$TMP_SRC\" -o Dir::Etc::sourceparts=- install -y --no-install-recommends $PKGS || { rm -f \"$TMP_SRC\"; exit 1; }\n");
        sb.Append("        rm -f \"$TMP_SRC\"\n");
        sb.Append("      else\n");
        sb.Append("        exit 1\n");
        sb.Append("      fi\n");
        sb.Append("    fi\n");
        sb.Append("  elif [ \"$PKG_MGR\" = dnf ]; then\n");
        sb.Append("    echo 'REBOT_STEP3_PCT:32:正在下载并安装缺失组件'\n");
        sb.Append("    $SUDO dnf install -y $PKGS\n");
        sb.Append("  elif [ \"$PKG_MGR\" = yum ]; then\n");
        sb.Append("    echo 'REBOT_STEP3_PCT:32:正在下载并安装缺失组件'\n");
        sb.Append("    $SUDO yum install -y $PKGS\n");
        sb.Append("  else\n");
        sb.Append("    echo '[错误] 未识别的包管理器，请手动安装 VNC 服务或桌面环境。'\n");
        sb.Append("    exit 1\n");
        sb.Append("  fi\n");
        sb.Append("fi\n");
        sb.Append("echo 'REBOT_STEP3_PCT:94:正在写入远端启动脚本'\n");
        sb.Append("echo '[配置] 写入用户级自动启动脚本 ~/.config/rebot-remote-desktop/auto_start.sh ...'\n");
        sb.Append("printf '%s' '").Append(autoGz).Append("' | base64 -d | gzip -dc > \"$HOME/.config/rebot-remote-desktop/auto_start.sh\"\n");
        sb.Append("chmod 700 \"$HOME/.config/rebot-remote-desktop/auto_start.sh\"\n");
        sb.Append("sh -n \"$HOME/.config/rebot-remote-desktop/auto_start.sh\"\n");
        sb.Append("echo 'REBOT_STEP3_PCT:97:正在写入文件传输接收端'\n");
        sb.Append("echo '[配置] 写入文件传输接收端 ~/.config/rebot-remote-desktop/recv.py ...'\n");
        sb.Append("printf '%s' '").Append(recvGz).Append("' | base64 -d | gzip -dc > \"$HOME/.config/rebot-remote-desktop/recv.py\"\n");
        sb.Append("chmod 700 \"$HOME/.config/rebot-remote-desktop/recv.py\"\n");
        sb.Append("if command -v python3 >/dev/null 2>&1; then python3 -m py_compile \"$HOME/.config/rebot-remote-desktop/recv.py\" || true; fi\n");
        sb.Append("echo \"OK:$KIND:$PORT\" > \"$HOME/.config/rebot-remote-desktop/provision.result\"\n");
        sb.Append("echo \"=== 完成！结果：OK:$KIND:$PORT ===\"\n");
        return sb.ToString();
    }

    internal static bool ParseStep3Progress(string line, double currentPct, out double nextPct, out string statusText, out bool hideFromLog)
    {
        nextPct = currentPct;
        statusText = null;
        hideFromLog = false;
        if (string.IsNullOrWhiteSpace(line)) return false;
        string t = line.Trim();
        const string prefix = "REBOT_STEP3_PCT:";
        if (t.StartsWith(prefix, StringComparison.Ordinal))
        {
            hideFromLog = true;
            string rest = t.Substring(prefix.Length);
            int colon = rest.IndexOf(':');
            double parsed;
            if (colon > 0 && double.TryParse(rest.Substring(0, colon), out parsed))
            {
                nextPct = Math.Max(currentPct, Math.Max(0, Math.Min(100, parsed)));
                statusText = rest.Substring(colon + 1).Trim();
                return true;
            }
            if (double.TryParse(rest, out parsed))
            {
                nextPct = Math.Max(currentPct, Math.Max(0, Math.Min(100, parsed)));
                return true;
            }
            return true;
        }
        if (t.StartsWith("Get:", StringComparison.Ordinal) || t.StartsWith("获取:", StringComparison.Ordinal))
        {
            nextPct = Math.Min(68, Math.Max(currentPct + 3, 35));
            statusText = "正在下载依赖包…";
            return true;
        }
        if (t.StartsWith("Fetched ", StringComparison.Ordinal) || t.StartsWith("已下载 ", StringComparison.Ordinal))
        {
            nextPct = Math.Max(currentPct, 70);
            statusText = "依赖包下载完成，准备解包…";
            return true;
        }
        if (t.StartsWith("Unpacking ", StringComparison.Ordinal) || t.StartsWith("正在解包 ", StringComparison.Ordinal))
        {
            nextPct = Math.Min(84, Math.Max(currentPct + 2, 72));
            statusText = "正在解包组件…";
            return true;
        }
        if (t.StartsWith("Setting up ", StringComparison.Ordinal) || t.StartsWith("正在设置 ", StringComparison.Ordinal))
        {
            nextPct = Math.Min(92, Math.Max(currentPct + 1.5, 85));
            statusText = "正在配置系统组件…";
            return true;
        }
        if (t.StartsWith("Installing ", StringComparison.Ordinal))
        {
            nextPct = Math.Min(86, Math.Max(currentPct + 3, 45));
            statusText = "正在安装系统组件…";
            return true;
        }
        if (t.StartsWith("Complete!", StringComparison.Ordinal))
        {
            nextPct = Math.Max(currentPct, 90);
            statusText = "系统组件安装完成";
            return true;
        }
        return false;
    }

    internal static ProvisionResult ShowDialog(Window owner, Machine m)
    {
        var dialog = new ProvisionDialog(owner, m);
        dialog.ShowDialog();
        return dialog.Result;
    }

    internal static ProvisionResult Execute(Machine m, Action<int, string, string, double> onStep, Action<string> onLog, CancellationToken cancel, bool forceInteractive, Func<string, string> promptPassword)
    {
        var res = new ProvisionResult { Kind = "vnc", DesktopPort = m.Desktop > 0 ? m.Desktop : 5900 };
        Vault.EnsureLocalSshKey();
        onStep(0, "进行中", "正在连接 SSH 并探测远端环境…", 18);
        onLog("尝试建立 SSH 连接：" + m.Address);

        string probeCmd = "printf '%s' '" + GzipBase64(ProbeScript) + "' | base64 -d | gzip -dc | sh";
        string probeOut = "", probeErr = "";
        int rc = RunSilentSsh(m, probeCmd, out probeOut, out probeErr, cancel);
        cancel.ThrowIfCancellationRequested();
        bool keyAuthed = (rc == 0 && probeOut.Contains("PKG_MGR="));

        if (!keyAuthed)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (!Vault.Has(m.Id))
                {
                    if (promptPassword == null) break;
                    string note = attempt == 0 ? null : "身份认证未通过，请重新核对 SSH 登录密码：";
                    onStep(0, "进行中", "等待输入首次 SSH 登录密码…", 22);
                    string entered = promptPassword(note);
                    if (string.IsNullOrEmpty(entered))
                        throw new OperationCanceledException();
                }
                onStep(0, "进行中", "正在使用本机加密凭据验证 SSH…", 28);
                rc = RunAskPassSsh(m, probeCmd, out probeOut, out probeErr, null, cancel);
                cancel.ThrowIfCancellationRequested();
                if (rc == 0 && probeOut.Contains("PKG_MGR=")) break;
                if (probeErr.IndexOf("Permission denied", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Vault.Delete(m.Id);
                    onLog("SSH 密码校验未通过，已清除错误凭据，请重新输入。");
                    continue;
                }
                break;
            }
        }

        if (rc != 0 || !probeOut.Contains("PKG_MGR="))
        {
            onStep(0, "需处理", "SSH 连接失败，请检查网络、端口或登录凭据", 28);
            onLog("SSH 错误：" + probeErr.Trim());
            res.Success = false;
            res.Summary = "SSH 连接失败：" + probeErr.Trim();
            return res;
        }

        onStep(0, "已完成", keyAuthed ? "SSH 密钥连接成功" : "SSH 凭据验证成功", 38);
        var plan = Analyze(probeOut);
        onStep(1, "已完成", plan.Summary, 58);
        onLog(plan.Summary);

        if (!plan.NeedsInstall && keyAuthed && !forceInteractive)
        {
            onStep(2, "进行中", "正在部署用户级启动脚本与传输接收端…", 78);
            string depOut = "", depErr = "";
            int depRc = RunSilentSsh(m, BuildDeployCommand(), out depOut, out depErr, cancel);
            cancel.ThrowIfCancellationRequested();
            if (depRc == 0 && depOut.Contains("DEPLOY_OK"))
            {
                res.Kind = plan.Kind;
                res.DesktopPort = plan.DesktopPort;
                res.KeyAuthReady = true;
                res.Summary = plan.Summary;
                res.Success = true;
                onStep(2, "已完成", "已部署远程桌面脚本与文件传输接收端", 90);
                onStep(3, "已完成", "环境已就绪（" + (res.Kind == "rdp" ? "xrdp" : "VNC") + " 端口 " + res.DesktopPort + "）", 100);
                onLog("自检通过：无需安装系统软件包，后续点击「打开远程桌面」即可一键连接。");
                return res;
            }
        }

        // Incremental deployment + SSH public key authorization in-dialog via ASKPASS (no black terminal needed when credential saved)
        onStep(2, "进行中", "正在执行增量依赖部署与免密公钥配置…", 72);
        string setupGz = GzipBase64(BuildInteractiveSetupScript(plan));
        string setupCmd = "printf '%s' '" + setupGz + "' | base64 -d | gzip -dc | sh";
        string sOut = "", sErr = "";
        int exitCode = RunAskPassSsh(m, setupCmd, out sOut, out sErr, line => onLog(line), cancel);
        cancel.ThrowIfCancellationRequested();
        if (exitCode != 0)
        {
            onStep(2, "需处理", "环境部署未完成（退出码 " + exitCode + "）", 72);
            onLog("部署退出码：" + exitCode + "。可点击「重试」再次执行。");
            res.Success = false;
            res.Summary = "部署未完成，退出码 " + exitCode;
            return res;
        }
        onStep(2, "已完成", "缺失组件、脚本与免密公钥已部署完成", 90);

        onStep(3, "进行中", "正在验证免密连接与服务参数…", 95);
        string rOut = "", rErr = "";
        int rRc = RunSilentSsh(m, "cat \"$HOME/.config/rebot-remote-desktop/provision.result\" 2>/dev/null || true", out rOut, out rErr, cancel);
        if (rRc == 0)
        {
            res.KeyAuthReady = true;
            string trimmed = (rOut ?? "").Trim();
            if (trimmed.StartsWith("OK:"))
            {
                var parts = trimmed.Split(':');
                if (parts.Length == 3)
                {
                    res.Kind = parts[1] == "rdp" ? "rdp" : "vnc";
                    int p;
                    if (int.TryParse(parts[2], out p) && p >= 1 && p <= 65535) res.DesktopPort = p;
                }
            }
        }
        else
        {
            res.Kind = plan.Kind;
            res.DesktopPort = plan.DesktopPort;
        }
        res.Success = true;
        res.Summary = "远端环境已就绪（" + (res.Kind == "rdp" ? "xrdp" : "VNC") + " 端口 " + res.DesktopPort + (res.KeyAuthReady ? "，已启用免密" : "") + "）。";
        onStep(3, "已完成", "环境已就绪（" + (res.Kind == "rdp" ? "xrdp" : "VNC") + " 端口 " + res.DesktopPort + "）", 100);
        onLog(res.Summary);
        return res;
    }
}

public sealed class ProvisionDialog : Window
{
    public ProvisionResult Result = new ProvisionResult();
    readonly Machine machine;
    readonly ProgressBar bar;
    readonly TextBlock[] badges = new TextBlock[4];
    readonly TextBlock[] details = new TextBlock[4];
    readonly Grid step3BarRow;
    readonly ProgressBar step3Bar;
    readonly TextBlock step3PctText;
    double step3Pct;
    readonly TextBox logBox;
    readonly Button primaryBtn, secondaryBtn;
    CancellationTokenSource cts = new CancellationTokenSource();
    bool started, finished;

    public ProvisionDialog(Window owner, Machine m)
    {
        machine = m;
        Title = "配置远端环境 · " + m.Name + " - " + Brand.Name;
        Brand.ApplyToWindow(this);
        Owner = owner;
        Width = 540;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.FromRgb(0xF8, 0xF9, 0xFB));
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
        FontSize = 15;
        Foreground = new SolidColorBrush(Color.FromRgb(0x19, 0x21, 0x2F));

        var root = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        root.Children.Add(new TextBlock { Text = "正在准备「" + m.Name + "」的远程桌面环境", FontSize = 20, FontWeight = FontWeights.SemiBold });
        root.Children.Add(new TextBlock { Text = m.Address + "  ·  自适应环境探测与增量依赖部署", FontSize = 14, Foreground = new SolidColorBrush(Color.FromRgb(0x53, 0x63, 0x7A)), Margin = new Thickness(0, 4, 0, 14) });

        bar = new ProgressBar { Height = 8, Minimum = 0, Maximum = 100, Value = 8, Margin = new Thickness(0, 0, 0, 14), Foreground = new SolidColorBrush(Color.FromRgb(0x06, 0x69, 0xD8)), Background = new SolidColorBrush(Color.FromRgb(0xDE, 0xE5, 0xF0)), BorderThickness = new Thickness(0) };
        root.Children.Add(bar);

        var card = new Border { Background = Brushes.White, CornerRadius = new CornerRadius(12), BorderBrush = new SolidColorBrush(Color.FromRgb(0xE1, 0xE5, 0xEB)), BorderThickness = new Thickness(1), Padding = new Thickness(16, 8, 16, 8) };
        var stepsPanel = new StackPanel();
        string[] names = { "1. 建立 SSH 连接并探测系统", "2. 识别桌面环境与显示状态", "3. 增量部署缺失组件与脚本", "4. 校验免密连接与服务参数" };
        for (int i = 0; i < 4; i++)
        {
            var row = new DockPanel { Margin = new Thickness(0, 7, 0, 7) };
            var badge = new TextBlock { Text = "待执行", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(0x6C, 0x7A, 0x8F)), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
            DockPanel.SetDock(badge, Dock.Right);
            row.Children.Add(badge);
            var left = new StackPanel();
            left.Children.Add(new TextBlock { Text = names[i], FontSize = 15, FontWeight = FontWeights.Medium });
            var det = new TextBlock { Text = "等待前一步完成", FontSize = 13, Foreground = new SolidColorBrush(Color.FromRgb(0x5C, 0x6A, 0x7E)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
            left.Children.Add(det);
            if (i == 2)
            {
                step3BarRow = new Grid { Margin = new Thickness(0, 6, 0, 2), Visibility = Visibility.Collapsed };
                step3BarRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                step3BarRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                step3Bar = new ProgressBar
                {
                    Height = 6,
                    Minimum = 0,
                    Maximum = 100,
                    Value = 0,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x06, 0x69, 0xD8)),
                    Background = new SolidColorBrush(Color.FromRgb(0xE6, 0xEC, 0xF5)),
                    BorderThickness = new Thickness(0)
                };
                Grid.SetColumn(step3Bar, 0);
                step3PctText = new TextBlock
                {
                    Text = "0%",
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x06, 0x69, 0xD8)),
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    MinWidth = 34,
                    TextAlignment = TextAlignment.Right
                };
                Grid.SetColumn(step3PctText, 1);
                step3BarRow.Children.Add(step3Bar);
                step3BarRow.Children.Add(step3PctText);
                left.Children.Add(step3BarRow);
            }
            row.Children.Add(left);
            stepsPanel.Children.Add(row);
            if (i < 3) stepsPanel.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(Color.FromRgb(0xEE, 0xF1, 0xF6)) });
            badges[i] = badge;
            details[i] = det;
        }
        card.Child = stepsPanel;
        root.Children.Add(card);

        logBox = new TextBox
        {
            IsReadOnly = true,
            Height = 96,
            Margin = new Thickness(0, 14, 0, 16),
            Padding = new Thickness(10, 8, 10, 8),
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xDC, 0xE2, 0xEC)),
            BorderThickness = new Thickness(1),
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.FromRgb(0x32, 0x43, 0x5B))
        };
        root.Children.Add(logBox);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        secondaryBtn = new Button { Content = "跳过，稍后配置", Height = 38, Padding = new Thickness(16, 0, 16, 0), Margin = new Thickness(0, 0, 10, 0), Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(0xD2, 0xDA, 0xE5)), BorderThickness = new Thickness(1), Cursor = System.Windows.Input.Cursors.Hand };
        primaryBtn = new Button { Content = "立即打开远程桌面", Height = 38, Padding = new Thickness(18, 0, 18, 0), Background = new SolidColorBrush(Color.FromRgb(0x06, 0x69, 0xD8)), Foreground = Brushes.White, BorderThickness = new Thickness(0), FontWeight = FontWeights.SemiBold, Visibility = Visibility.Collapsed, Cursor = System.Windows.Input.Cursors.Hand };
        footer.Children.Add(secondaryBtn);
        footer.Children.Add(primaryBtn);
        root.Children.Add(footer);

        Content = root;

        secondaryBtn.Click += delegate
        {
            if (!finished) { cts.Cancel(); }
            Close();
        };
        primaryBtn.Click += delegate
        {
            if (Result.Success)
            {
                Result.OpenAfter = true;
                Close();
            }
            else
            {
                StartWork(true);
            }
        };
        Closing += delegate { if (!finished) cts.Cancel(); };
        Loaded += delegate { if (!started) { started = true; StartWork(false); } };
    }

    public void SetStepForPreview(int index, string state, string detail, double progress, string log)
    {
        SetStep(index, state, detail, progress);
        if (!string.IsNullOrEmpty(log)) logBox.AppendText(log + Environment.NewLine);
    }

    public void SetStep3ProgressForPreview(double pct, string detail)
    {
        UpdateStep3Progress(pct, detail);
    }

    void UpdateStep3Progress(double pct, string detail)
    {
        double clamped = Math.Max(0, Math.Min(100, pct));
        step3Pct = Math.Max(step3Pct, clamped);
        step3BarRow.Visibility = Visibility.Visible;
        step3Bar.Value = step3Pct;
        step3PctText.Text = ((int)Math.Round(step3Pct)) + "%";
        if (!string.IsNullOrEmpty(detail)) details[2].Text = detail;
        double overall = 60 + step3Pct * 0.30;
        if (overall > bar.Value) bar.Value = Math.Min(90, overall);
    }

    void SetStep(int index, string state, string detail, double progress)
    {
        badges[index].Text = state;
        if (state == "已完成") badges[index].Foreground = new SolidColorBrush(Color.FromRgb(0x11, 0x7A, 0x45));
        else if (state == "进行中") badges[index].Foreground = new SolidColorBrush(Color.FromRgb(0x06, 0x69, 0xD8));
        else if (state == "需处理") badges[index].Foreground = new SolidColorBrush(Color.FromRgb(0xC2, 0x41, 0x0C));
        else badges[index].Foreground = new SolidColorBrush(Color.FromRgb(0x6C, 0x7A, 0x8F));
        details[index].Text = detail;
        if (index == 2)
        {
            if (state == "进行中")
            {
                var blue = new SolidColorBrush(Color.FromRgb(0x06, 0x69, 0xD8));
                step3Bar.Foreground = blue;
                step3PctText.Foreground = blue;
                step3BarRow.Visibility = Visibility.Visible;
                if (step3Pct < 5)
                {
                    step3Pct = 5;
                    step3Bar.Value = 5;
                    step3PctText.Text = "5%";
                }
            }
            else if (state == "已完成")
            {
                var green = new SolidColorBrush(Color.FromRgb(0x11, 0x7A, 0x45));
                step3Bar.Foreground = green;
                step3PctText.Foreground = green;
                step3BarRow.Visibility = Visibility.Visible;
                step3Pct = 100;
                step3Bar.Value = 100;
                step3PctText.Text = "100%";
            }
            else if (state == "需处理")
            {
                var err = new SolidColorBrush(Color.FromRgb(0xC2, 0x41, 0x0C));
                step3Bar.Foreground = err;
                step3PctText.Foreground = err;
                step3BarRow.Visibility = Visibility.Visible;
            }
        }
        if (progress > bar.Value) bar.Value = Math.Min(100, progress);
    }

    void StartWork(bool forceInteractive)
    {
        finished = false;
        cts = new CancellationTokenSource();
        bar.Value = 12;
        step3Pct = 0;
        step3Bar.Value = 0;
        step3PctText.Text = "0%";
        step3BarRow.Visibility = Visibility.Collapsed;
        secondaryBtn.Content = "跳过，稍后配置";
        primaryBtn.Visibility = Visibility.Collapsed;
        Task.Run(delegate
        {
            try
            {
                var res = Provision.Execute(
                    machine,
                    (idx, state, det, prog) => Dispatcher.BeginInvoke(new Action(() => SetStep(idx, state, det, prog))),
                    line => Dispatcher.BeginInvoke(new Action(() =>
                    {
                        double nextPct;
                        string stText;
                        bool hide;
                        if (Provision.ParseStep3Progress(line, step3Pct, out nextPct, out stText, out hide))
                            UpdateStep3Progress(nextPct, stText);
                        if (!hide)
                        {
                            logBox.AppendText(line + Environment.NewLine);
                            logBox.ScrollToEnd();
                        }
                    })),
                    cts.Token,
                    forceInteractive,
                    note => Vault.PromptPassword(this, machine, note));
                Result = res;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    finished = true;
                    if (res.Success)
                    {
                        bar.Value = 100;
                        secondaryBtn.Content = "完成";
                        primaryBtn.Content = "立即打开远程桌面";
                        primaryBtn.Visibility = Visibility.Visible;
                    }
                    else
                    {
                        secondaryBtn.Content = "关闭";
                        primaryBtn.Content = "重试配置";
                        primaryBtn.Visibility = Visibility.Visible;
                    }
                }));
            }
            catch (OperationCanceledException)
            {
                Dispatcher.BeginInvoke(new Action(() => { finished = true; }));
            }
            catch (Exception ex)
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    finished = true;
                    Result = new ProvisionResult { Success = false, Summary = ex.Message };
                    SetStep(0, "需处理", ex.Message, bar.Value);
                    logBox.AppendText("错误：" + ex.Message + Environment.NewLine);
                    secondaryBtn.Content = "关闭";
                    primaryBtn.Content = "重试配置";
                    primaryBtn.Visibility = Visibility.Visible;
                }));
            }
        });
    }
}
