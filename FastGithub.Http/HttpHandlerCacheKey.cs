using FastGithub.Configuration;

namespace FastGithub.Http
{
    /// <summary>
    /// HTTP 处理器缓存键，由请求域名和域名配置组成。
    /// </summary>
    record HttpHandlerCacheKey
    {
        /// <summary>
        /// 域名
        /// </summary>
        public string Domain { get; }

        /// <summary>
        /// 域名配置
        /// </summary>
        public DomainConfig DomainConfig { get; }

        /// <summary>
        /// 创建处理器缓存键。
        /// </summary>
        /// <param name="domain"></param>
        /// <param name="domainConfig"></param>
        public HttpHandlerCacheKey(string domain, DomainConfig domainConfig)
        {
            this.Domain = domain;
            this.DomainConfig = domainConfig;
        }
    }
}
