using System;
using System.Collections.Generic;
using System.Linq;

namespace FastGithub.Configuration
{
    /// <summary>
    /// 透明拦截运行态不可变快照，供 /diagnostics 端点与自检读取。
    /// </summary>
    public sealed class PacketInterceptSnapshot
    {
        public const string ModeUnsupported = "unsupported";
        public const string ModeStarting = "starting";
        public const string ModeTransparent = "transparent";
        public const string ModeDegraded = "degraded";
        public const string ModeStopped = "stopped";

        public const string StatusUnsupported = "unsupported";
        public const string StatusStarting = "starting";
        public const string StatusNotNeeded = "not_needed";
        public const string StatusActive = "active";
        public const string StatusDegraded = "degraded";
        public const string StatusStopped = "stopped";

        public PacketInterceptSnapshot(
            string mode,
            string dnsStatus,
            string? dnsError,
            string tcpStatus,
            string? tcpError,
            int activeTcpRedirectCount,
            int expectedTcpRedirectCount)
        {
            this.Mode = mode;
            this.DnsStatus = dnsStatus;
            this.DnsError = dnsError;
            this.TcpStatus = tcpStatus;
            this.TcpError = tcpError;
            this.ActiveTcpRedirectCount = activeTcpRedirectCount;
            this.ExpectedTcpRedirectCount = expectedTcpRedirectCount;
        }

        /// <summary>
        /// 聚合后的透明拦截模式：unsupported / starting / transparent / degraded / stopped。
        /// </summary>
        public string Mode { get; }

        /// <summary>
        /// DNS 拦截器状态。
        /// </summary>
        public string DnsStatus { get; }

        /// <summary>
        /// DNS 拦截器失败原因（仅异常降级时有值）。
        /// </summary>
        public string? DnsError { get; }

        /// <summary>
        /// TCP 端口改写拦截器状态（全部端口未冲突直接监听时为 not_needed）。
        /// </summary>
        public string TcpStatus { get; }

        /// <summary>
        /// TCP 拦截器失败原因（仅异常降级时有值）。
        /// </summary>
        public string? TcpError { get; }

        /// <summary>
        /// 当前已激活的 TCP 端口改写拦截器数量。
        /// </summary>
        public int ActiveTcpRedirectCount { get; }

        /// <summary>
        /// 需要启动的 TCP 端口改写拦截器总数。
        /// </summary>
        public int ExpectedTcpRedirectCount { get; }

        /// <summary>
        /// 透明拦截是否已全链路生效。
        /// </summary>
        public bool IsTransparentActive => this.Mode == ModeTransparent;

        /// <summary>
        /// 是否因驱动加载或运行异常进入降级状态。
        /// </summary>
        public bool IsDegraded => this.Mode == ModeDegraded;
    }

    /// <summary>
    /// 线程安全的透明拦截运行态追踪器。
    /// 独立为可实例化类，便于 --SelfTest 在不污染全局状态的情况下验证状态迁移。
    /// </summary>
    public sealed class PacketInterceptTracker
    {
        private readonly object syncRoot = new();
        private readonly bool isSupported;
        private readonly HashSet<string> activeTcpInterceptors = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> failedTcpInterceptors = new(StringComparer.Ordinal);

        private string dnsStatus;
        private string? dnsError;
        private string tcpStatus;
        private int expectedTcpRedirectCount;

        public PacketInterceptTracker(bool isSupported)
        {
            this.isSupported = isSupported;
            this.dnsStatus = isSupported ? PacketInterceptSnapshot.StatusStarting : PacketInterceptSnapshot.StatusUnsupported;
            this.tcpStatus = isSupported ? PacketInterceptSnapshot.StatusStarting : PacketInterceptSnapshot.StatusUnsupported;
        }

        public void MarkDnsStarting()
        {
            if (this.isSupported == false)
            {
                return;
            }

            lock (this.syncRoot)
            {
                this.dnsStatus = PacketInterceptSnapshot.StatusStarting;
                this.dnsError = null;
            }
        }

        public void MarkDnsActive()
        {
            if (this.isSupported == false)
            {
                return;
            }

            lock (this.syncRoot)
            {
                this.dnsStatus = PacketInterceptSnapshot.StatusActive;
                this.dnsError = null;
            }
        }

        public void MarkDnsDegraded(string error)
        {
            if (this.isSupported == false)
            {
                return;
            }

            lock (this.syncRoot)
            {
                this.dnsStatus = PacketInterceptSnapshot.StatusDegraded;
                this.dnsError = NormalizeError(error);
            }
        }

        public void MarkDnsStopped()
        {
            if (this.isSupported == false)
            {
                return;
            }

            lock (this.syncRoot)
            {
                // 已经进入降级态时不覆写失败信息，避免停机或退出路径掩盖真实故障。
                if (this.dnsStatus != PacketInterceptSnapshot.StatusDegraded)
                {
                    this.dnsStatus = PacketInterceptSnapshot.StatusStopped;
                }
            }
        }

        /// <summary>
        /// 配置本次启动需要打开 WinDivert 改写端口的 TCP 拦截器数量。
        /// 全部目标端口（80/443/22/9418）直接监听无冲突时传 0，状态直接标为 not_needed。
        /// </summary>
        public void ConfigureTcpRedirects(int expectedCount)
        {
            if (this.isSupported == false)
            {
                return;
            }

            lock (this.syncRoot)
            {
                this.activeTcpInterceptors.Clear();
                this.failedTcpInterceptors.Clear();
                this.expectedTcpRedirectCount = Math.Max(0, expectedCount);
                this.tcpStatus = this.expectedTcpRedirectCount == 0
                    ? PacketInterceptSnapshot.StatusNotNeeded
                    : PacketInterceptSnapshot.StatusStarting;
            }
        }

        public void MarkTcpInterceptorActive(string name)
        {
            if (this.isSupported == false)
            {
                return;
            }

            lock (this.syncRoot)
            {
                this.activeTcpInterceptors.Add(name);
                if (this.failedTcpInterceptors.Count == 0 &&
                    this.expectedTcpRedirectCount > 0 &&
                    this.activeTcpInterceptors.Count >= this.expectedTcpRedirectCount)
                {
                    this.tcpStatus = PacketInterceptSnapshot.StatusActive;
                }
            }
        }

        public void MarkTcpInterceptorDegraded(string name, string error)
        {
            if (this.isSupported == false)
            {
                return;
            }

            lock (this.syncRoot)
            {
                this.activeTcpInterceptors.Remove(name);
                this.failedTcpInterceptors[name] = NormalizeError(error);
                this.tcpStatus = PacketInterceptSnapshot.StatusDegraded;
            }
        }

        public void MarkTcpStopped()
        {
            if (this.isSupported == false)
            {
                return;
            }

            lock (this.syncRoot)
            {
                if (this.tcpStatus != PacketInterceptSnapshot.StatusDegraded &&
                    this.tcpStatus != PacketInterceptSnapshot.StatusNotNeeded)
                {
                    this.tcpStatus = PacketInterceptSnapshot.StatusStopped;
                }
            }
        }

        public PacketInterceptSnapshot GetSnapshot()
        {
            lock (this.syncRoot)
            {
                if (this.isSupported == false)
                {
                    return new PacketInterceptSnapshot(
                        PacketInterceptSnapshot.ModeUnsupported,
                        PacketInterceptSnapshot.StatusUnsupported,
                        null,
                        PacketInterceptSnapshot.StatusUnsupported,
                        null,
                        0,
                        0);
                }

                var tcpError = this.failedTcpInterceptors.Count == 0
                    ? null
                    : string.Join("; ", this.failedTcpInterceptors.Select(item => $"{item.Key}: {item.Value}"));

                string mode;
                if (this.dnsStatus == PacketInterceptSnapshot.StatusDegraded ||
                    this.tcpStatus == PacketInterceptSnapshot.StatusDegraded)
                {
                    mode = PacketInterceptSnapshot.ModeDegraded;
                }
                else if (this.dnsStatus == PacketInterceptSnapshot.StatusActive &&
                    (this.tcpStatus == PacketInterceptSnapshot.StatusActive ||
                     this.tcpStatus == PacketInterceptSnapshot.StatusNotNeeded))
                {
                    mode = PacketInterceptSnapshot.ModeTransparent;
                }
                else if (this.dnsStatus == PacketInterceptSnapshot.StatusStopped ||
                    this.tcpStatus == PacketInterceptSnapshot.StatusStopped)
                {
                    mode = PacketInterceptSnapshot.ModeStopped;
                }
                else
                {
                    mode = PacketInterceptSnapshot.ModeStarting;
                }

                return new PacketInterceptSnapshot(
                    mode,
                    this.dnsStatus,
                    this.dnsError,
                    this.tcpStatus,
                    tcpError,
                    this.activeTcpInterceptors.Count,
                    this.expectedTcpRedirectCount);
            }
        }

        private static string NormalizeError(string? error)
        {
            if (string.IsNullOrWhiteSpace(error))
            {
                return "未知异常";
            }

            return error.Replace('\r', ' ').Replace('\n', ' ').Trim();
        }
    }

    /// <summary>
    /// 全局透明拦截运行态共享入口。
    /// 放在 Configuration 层与 HttpProxyRuntimeState 保持一致：PacketIntercept（写入方）
    /// 与 FastGithub 主程序（/diagnostics 读取方）均可直接访问。
    /// </summary>
    public static class PacketInterceptRuntimeState
    {
        public static PacketInterceptTracker Tracker { get; } = new(OperatingSystem.IsWindows());

        public static PacketInterceptSnapshot GetSnapshot() => Tracker.GetSnapshot();
    }
}
