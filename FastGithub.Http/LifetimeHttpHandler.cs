using FastGithub.DomainResolve;
using Microsoft.Extensions.Logging;
using System;
using System.Net.Http;
using System.Threading;

namespace FastGithub.Http
{
    /// <summary>
    /// 到期后通知工厂替换缓存中的实例，已有客户端仍可继续使用。
    /// </summary>
    sealed class LifetimeHttpHandler : DelegatingHandler
    {
        private readonly Timer timer;

        public HttpHandlerCacheKey CacheKey { get; }

        /// <summary>
        /// 具有生命周期的HttpHandler
        /// </summary>
        /// <param name="domainResolver"></param>
        /// <param name="cacheKey"></param>
        /// <param name="lifetime"></param>
        /// <param name="deactivateAction"></param>
        public LifetimeHttpHandler(IDomainResolver domainResolver, HttpHandlerCacheKey cacheKey, TimeSpan lifetime,
            Action<LifetimeHttpHandler> deactivateAction, ILogger<HttpClientHandler> logger, GitHubConnectionStatus gitHubConnectionStatus)
        {
            this.CacheKey = cacheKey;
            this.InnerHandler = new HttpClientHandler(cacheKey.DomainConfig, domainResolver, logger, gitHubConnectionStatus);
            this.timer = new Timer(this.OnTimerCallback, deactivateAction, lifetime, Timeout.InfiniteTimeSpan);
        }

        /// <summary>
        /// timer触发时
        /// </summary>
        /// <param name="state"></param>
        private void OnTimerCallback(object? state)
        {
            this.timer.Dispose();
            ((Action<LifetimeHttpHandler>)(state!))(this);
        }

        /// <summary>
        /// 内层处理器由清理器在此包装实例不再被引用后释放。
        /// </summary>
        /// <param name="disposing"></param>
        protected override void Dispose(bool disposing)
        {
        }
    }
}
