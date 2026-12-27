using FastGithub.Configuration;
using System.Threading;

namespace FastGithub.Http
{
    /// <summary>
    /// 表示请求上下文
    /// </summary>
    sealed class RequestContext
    {
        /// <summary>
        /// 获取或设置是否为https请求
        /// </summary>
        public bool IsHttps { get; }

        /// <summary>
        /// 获取或设置Sni值
        /// </summary>
        public TlsSniPattern TlsSniValue { get; }

        /// <summary>
        /// 【v2.6.15 P0-1】本请求的整体预算令牌（含域名 Timeout 与调用方取消）。
        /// <para>
        /// SocketsHttpHandler 的 ConnectCallback 只收到"建连阶段"的令牌，它与外层
        /// 请求预算是两条互不相通的链路。于是候选解析（DoH/明文 DNS）阶段完全不受
        /// 请求预算约束：实测 github.com 配置 25s，失败请求却跑了 34.5~35.6s ——
        /// 25s 预算在解析阶段"空转"，到期后建连阶段又独立花了 10s 总预算。
        /// 把请求级令牌挂进请求上下文，ConnectCallback 即可把它链接进来，
        /// 让解析、建连、传输共享同一个截止时间。
        /// </para>
        /// </summary>
        public CancellationToken RequestAborted { get; }

        /// <summary>
        /// 请求上下文
        /// </summary>
        /// <param name="isHttps"></param>
        /// <param name="tlsSniValue"></param>
        public RequestContext(bool isHttps, TlsSniPattern tlsSniValue)
            : this(isHttps, tlsSniValue, default)
        {
        }

        /// <summary>
        /// 请求上下文
        /// </summary>
        /// <param name="isHttps"></param>
        /// <param name="tlsSniValue"></param>
        /// <param name="requestAborted">请求整体预算令牌</param>
        public RequestContext(bool isHttps, TlsSniPattern tlsSniValue, CancellationToken requestAborted)
        {
            IsHttps = isHttps;
            TlsSniValue = tlsSniValue;
            RequestAborted = requestAborted;
        }
    }
}
