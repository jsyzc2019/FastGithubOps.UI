using System;
using System.Linq;
using System.Net;

namespace FastGithub.Configuration
{
    /// <summary>
    /// 域名配置
    /// </summary>
    public record DomainConfig
    {
        /// <summary>
        /// 是否发送SNI
        /// </summary>
        public bool TlsSni { get; init; }

        /// <summary>
        /// 自定义SNI值的表达式
        /// </summary>
        public string? TlsSniPattern { get; init; }

        /// <summary>
        /// 是否忽略服务器证书域名不匹配
        /// 当不发送SNI时服务器可能发回域名不匹配的证书
        /// </summary>
        public bool TlsIgnoreNameMismatch { get; init; }

        /// <summary>
        /// 使用的ip地址
        /// </summary>
        public IPAddress? IPAddress { get; init; }

        /// <summary>
        /// 使用的 IP 地址列表（按优先级降序）。
        /// <para>
        /// 用于固定多个候选 IP：首个连不上时依次回退，全部失败再回退到动态解析。
        /// 与 <see cref="IPAddress"/> 同时配置时本列表优先（可覆盖单 IP 的场景）。
        /// </para>
        /// </summary>
        public IPAddress[]? IPAddresses { get; init; }

        /// <summary>
        /// 建连和等待上游响应头的请求预算。
        /// </summary>
        public TimeSpan? Timeout { get; init; }

        /// <summary>
        /// 单个候选 IP 的超时上限。出站建连的 TCP 和 TLS 共用候选时间片，
        /// 还受所有候选的总建连时限约束。后台测速以此值限制单次 TCP 探测。
        /// </summary>
        public TimeSpan? ConnectTimeout { get; init; }

        /// <summary>
        /// 目的地
        /// 格式为相对或绝对uri
        /// </summary>
        public Uri? Destination { get; init; }

        /// <summary>
        /// 自定义响应
        /// </summary>
        public ResponseConfig? Response { get; init; }

        /// <summary>
        /// 读取用于拨号的固定地址，列表优先于旧的单 IP 字段。
        /// </summary>
        public IPAddress[] GetFixedAddresses()
        {
            if (this.IPAddresses is { Length: > 0 } addresses)
            {
                return addresses.OfType<IPAddress>().ToArray();
            }

            return this.IPAddress is { } address ? new[] { address } : Array.Empty<IPAddress>();
        }

        /// <summary>
        /// 获取TlsSniPattern
        /// </summary>
        /// <returns></returns>
        public TlsSniPattern GetTlsSniPattern()
        {
            if (this.TlsSni == false)
            {
                return Configuration.TlsSniPattern.None;
            }
            if (string.IsNullOrEmpty(this.TlsSniPattern))
            {
                return Configuration.TlsSniPattern.Domain;
            }
            return new TlsSniPattern(this.TlsSniPattern);
        } 
    }
}
