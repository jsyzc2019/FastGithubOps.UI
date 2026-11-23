using Newtonsoft.Json;
using System.Text;

namespace FastGithub.UI
{
    /// <summary>
    /// 对应后端 /diagnostics 端点的 JSON 响应快照（字段全部可空以兼容旧版后端）。
    /// </summary>
    internal sealed class DiagnosticsSnapshot
    {
        [JsonProperty("caCert")]
        public CaCertInfo? CaCert { get; set; }

        [JsonProperty("listeners")]
        public ListenersInfo? Listeners { get; set; }

        [JsonProperty("packetIntercept")]
        public PacketInterceptInfo? PacketIntercept { get; set; }

        internal sealed class CaCertInfo
        {
            [JsonProperty("path")]
            public string? Path { get; set; }

            [JsonProperty("trusted")]
            public bool? Trusted { get; set; }
        }

        internal sealed class ListenersInfo
        {
            [JsonProperty("uiHttpPort")]
            public int? UiHttpPort { get; set; }

            [JsonProperty("httpPort")]
            public int? HttpPort { get; set; }

            [JsonProperty("httpsPort")]
            public int? HttpsPort { get; set; }

            [JsonProperty("httpProxyPort")]
            public int? HttpProxyPort { get; set; }
        }

        internal sealed class PacketInterceptInfo
        {
            [JsonProperty("mode")]
            public string? Mode { get; set; }

            [JsonProperty("dnsStatus")]
            public string? DnsStatus { get; set; }

            [JsonProperty("dnsError")]
            public string? DnsError { get; set; }

            [JsonProperty("tcpStatus")]
            public string? TcpStatus { get; set; }

            [JsonProperty("tcpError")]
            public string? TcpError { get; set; }

            [JsonProperty("activeTcpRedirectCount")]
            public int ActiveTcpRedirectCount { get; set; }

            [JsonProperty("expectedTcpRedirectCount")]
            public int ExpectedTcpRedirectCount { get; set; }
        }

        /// <summary>
        /// 状态条与托盘文案的渲染结果。
        /// </summary>
        internal sealed class RunModePresentation
        {
            public RunModePresentation(
                string backgroundHex,
                string dotHex,
                string foregroundHex,
                string statusText,
                string statusToolTip,
                string trayText,
                bool isTransparentActive,
                bool isDegraded)
            {
                this.BackgroundHex = backgroundHex;
                this.DotHex = dotHex;
                this.ForegroundHex = foregroundHex;
                this.StatusText = statusText;
                this.StatusToolTip = statusToolTip;
                this.TrayText = trayText;
                this.IsTransparentActive = isTransparentActive;
                this.IsDegraded = isDegraded;
            }

            public string BackgroundHex { get; }
            public string DotHex { get; }
            public string ForegroundHex { get; }
            public string StatusText { get; }
            public string StatusToolTip { get; }
            public string TrayText { get; }
            public bool IsTransparentActive { get; }
            public bool IsDegraded { get; }
        }

        public static RunModePresentation BuildPresentation(
            DiagnosticsSnapshot? snapshot,
            string? backendStartError,
            bool backendUnreachable,
            string appName)
        {
            if (string.IsNullOrEmpty(backendStartError) == false)
            {
                return new RunModePresentation(
                    "#FCEBEB",
                    "#A32D2D",
                    "#501313",
                    $"后端未启动 · {backendStartError}",
                    "已以管理员权限打开 UI，但后端进程未能启动，当前无加速效果",
                    $"{appName} · 后端未启动",
                    isTransparentActive: false,
                    isDegraded: true);
            }

            if (snapshot == null)
            {
                if (backendUnreachable)
                {
                    return new RunModePresentation(
                        "#FCEBEB",
                        "#A32D2D",
                        "#501313",
                        "已以管理员权限启动 · 未连接到后端服务",
                        "无法访问后端本地诊断接口，请查看「日志」页或 logs/log.txt",
                        $"{appName} · 后端未连接",
                        isTransparentActive: false,
                        isDegraded: true);
                }

                return new RunModePresentation(
                    "#F3F4F6",
                    "#6B7280",
                    "#374151",
                    "已以管理员权限启动 · 正在确认透明拦截状态…",
                    "正在向后端查询 WinDivert 透明拦截与 CA 证书状态",
                    $"{appName} · 管理员",
                    isTransparentActive: false,
                    isDegraded: false);
            }

            var intercept = snapshot.PacketIntercept;
            if (intercept == null || string.IsNullOrEmpty(intercept.Mode))
            {
                return new RunModePresentation(
                    "#F3F4F6",
                    "#6B7280",
                    "#374151",
                    "已以管理员身份运行 · 后端未上报透明拦截状态",
                    "当前后端版本未提供透明拦截诊断字段，可点击「状态说明」查看验证方法",
                    $"{appName} · 管理员",
                    isTransparentActive: false,
                    isDegraded: false);
            }

            if (intercept.Mode == "transparent")
            {
                if (snapshot.CaCert != null && snapshot.CaCert.Trusted == false)
                {
                    return new RunModePresentation(
                        "#FEF3C7",
                        "#B45309",
                        "#78350F",
                        "管理员模式 · 透明拦截运行中，但 CA 证书未被系统信任",
                        "WinDivert 透明拦截已生效，但本地根证书未受信任，部分客户端 HTTPS 可能校验失败",
                        $"{appName} · CA证书未信任",
                        isTransparentActive: true,
                        isDegraded: false);
                }

                return new RunModePresentation(
                    "#EAF3DE",
                    "#3B6D11",
                    "#173404",
                    "管理员模式 · 透明拦截运行中",
                    "已以管理员身份运行，WinDivert 透明拦截已加载并生效",
                    $"{appName} · 管理员",
                    isTransparentActive: true,
                    isDegraded: false);
            }

            if (intercept.Mode == "degraded")
            {
                var proxyPort = snapshot.Listeners?.HttpProxyPort;
                var statusText = proxyPort.HasValue
                    ? $"已提权但透明拦截失效 · 已降级为正向代理 127.0.0.1:{proxyPort.Value}"
                    : "已提权但透明拦截失效 · 正向代理也未启动";
                var tooltip = proxyPort.HasValue
                    ? $"WinDivert 驱动加载或运行失败（多为安全软件拦截），已自动回滚代理例外；可临时设置系统代理 http://127.0.0.1:{proxyPort.Value}"
                    : "WinDivert 驱动加载失败且正向代理端口被占用，请查看日志并检查安全软件拦截";

                return new RunModePresentation(
                    "#FCEBEB",
                    "#A32D2D",
                    "#501313",
                    statusText,
                    tooltip,
                    $"{appName} · 透明拦截异常",
                    isTransparentActive: false,
                    isDegraded: true);
            }

            if (intercept.Mode == "starting")
            {
                return new RunModePresentation(
                    "#F3F4F6",
                    "#6B7280",
                    "#374151",
                    "已以管理员权限启动 · 正在加载透明拦截驱动…",
                    "后端已启动，正在等待 WinDivert 驱动完成初始化",
                    $"{appName} · 管理员",
                    isTransparentActive: false,
                    isDegraded: false);
            }

            return new RunModePresentation(
                "#F3F4F6",
                "#6B7280",
                "#374151",
                $"已以管理员身份运行 · 拦截状态：{FormatMode(intercept.Mode)}",
                "点击右侧「状态说明」查看完整诊断信息",
                $"{appName} · 管理员",
                isTransparentActive: false,
                isDegraded: false);
        }

        public static string BuildDetailMessage(
            DiagnosticsSnapshot? snapshot,
            string? backendStartError,
            bool backendUnreachable)
        {
            var sb = new StringBuilder();
            sb.AppendLine("进程权限：管理员（已提升）");

            if (string.IsNullOrEmpty(backendStartError) == false)
            {
                sb.AppendLine($"后端进程：未启动（{backendStartError}）");
                sb.AppendLine();
                sb.AppendLine("请确认 fastgithub.exe 与 FastGithub.UI.exe 位于同一目录，且未被安全软件隔离后重新启动。");
                return sb.ToString().TrimEnd();
            }

            if (snapshot == null)
            {
                sb.AppendLine(backendUnreachable
                    ? "后端诊断：无法连接到本地后端服务，请查看「日志」页或 logs/log.txt。"
                    : "后端诊断：正在初始化中，请稍后再次点击查看。");
            }
            else
            {
                var intercept = snapshot.PacketIntercept;
                if (intercept == null || string.IsNullOrEmpty(intercept.Mode))
                {
                    sb.AppendLine("透明拦截：后端未上报拦截状态（可能为旧版后端）");
                }
                else
                {
                    sb.AppendLine($"透明拦截：{FormatMode(intercept.Mode)}");
                    sb.AppendLine($"  DNS 拦截：{FormatComponentStatus(intercept.DnsStatus, intercept.DnsError)}");
                    sb.AppendLine($"  TCP 改写：{FormatTcpStatus(intercept)}");
                }

                if (snapshot.CaCert != null)
                {
                    var trustText = snapshot.CaCert.Trusted == true
                        ? "已受系统信任"
                        : snapshot.CaCert.Trusted == false
                            ? "未被系统信任（可能导致部分客户端 HTTPS 报错）"
                            : "未知";
                    sb.AppendLine($"CA 证书：{trustText}");
                    if (string.IsNullOrEmpty(snapshot.CaCert.Path) == false)
                    {
                        sb.AppendLine($"  证书路径：{snapshot.CaCert.Path}");
                    }
                }

                if (snapshot.Listeners != null)
                {
                    sb.AppendLine(snapshot.Listeners.HttpProxyPort.HasValue
                        ? $"正向代理：http://127.0.0.1:{snapshot.Listeners.HttpProxyPort.Value}（兜底可用）"
                        : "正向代理：未监听（端口可能被其它进程占用）");
                }
            }

            sb.AppendLine();
            if (snapshot?.PacketIntercept?.Mode == "degraded")
            {
                sb.AppendLine("排查与临时方案：");
                sb.AppendLine("1. 透明拦截失效通常由杀毒软件拦截 WinDivert 驱动或其它 WinDivert 工具冲突引起，请将其加入白名单后重启。");
                if (snapshot.Listeners?.HttpProxyPort.HasValue == true)
                {
                    var port = snapshot.Listeners.HttpProxyPort.Value;
                    sb.AppendLine($"2. 驱动恢复前，可将系统代理临时设置为 http://127.0.0.1:{port} 继续加速。");
                }
            }
            else
            {
                sb.AppendLine("手动自检命令（PowerShell）：");
                sb.AppendLine("    Resolve-DnsName github.com -Type A");
                sb.AppendLine("返回 127.0.0.1 表示 DNS 透明拦截正在工作；若返回公网 IP，请检查安全软件是否拦截了 WinDivert 驱动。");
            }

            return sb.ToString().TrimEnd();
        }

        private static string FormatMode(string? mode)
        {
            switch (mode)
            {
                case "transparent":
                    return "已生效（WinDivert 透明拦截运行中）";
                case "degraded":
                    return "已失效（已降级为正向代理兜底）";
                case "starting":
                    return "初始化中";
                case "stopped":
                    return "已停止";
                case "unsupported":
                    return "当前平台不支持";
                default:
                    return mode ?? "未知";
            }
        }

        private static string FormatComponentStatus(string? status, string? error)
        {
            string label;
            switch (status)
            {
                case "active":
                    label = "运行中";
                    break;
                case "not_needed":
                    label = "无需端口改写（直听原端口）";
                    break;
                case "degraded":
                    label = "异常失效";
                    break;
                case "starting":
                    label = "启动中";
                    break;
                case "stopped":
                    label = "已停止";
                    break;
                default:
                    label = status ?? "未知";
                    break;
            }

            return string.IsNullOrEmpty(error) ? label : $"{label}（{error}）";
        }

        private static string FormatTcpStatus(PacketInterceptInfo intercept)
        {
            var baseText = FormatComponentStatus(intercept.TcpStatus, intercept.TcpError);
            if (intercept.ExpectedTcpRedirectCount > 0)
            {
                return $"{baseText} [{intercept.ActiveTcpRedirectCount}/{intercept.ExpectedTcpRedirectCount}]";
            }

            return baseText;
        }
    }
}
