using FastGithub.Configuration;
using FastGithub.DomainResolve;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;

namespace FastGithub.Http
{
    /// <summary>
    /// HttpClient工厂
    /// </summary>
    sealed class HttpClientFactory : IHttpClientFactory
    {
        private readonly IDomainResolver domainResolver;
        private readonly GitHubConnectionStatus gitHubConnectionStatus;
        private readonly ILogger<HttpClientHandler> handlerLogger;

        /// <summary>
        /// 某个缓存键首次创建的处理器在 10 秒后退出缓存。
        /// </summary>
        private readonly TimeSpan initialHandlerLifetime = TimeSpan.FromSeconds(10d);

        /// <summary>
        /// 此后为同一键创建的处理器在 100 秒后退出缓存。
        /// </summary>
        private readonly TimeSpan replacementHandlerLifetime = TimeSpan.FromSeconds(100d);

        /// <summary>
        /// LifetimeHttpHandler清理器
        /// </summary>
        private readonly LifetimeHttpHandlerCleaner httpHandlerCleaner = new();

        /// <summary>
        /// 按域名和域名配置缓存处理器。并发取同一个键时，由 Lazy 创建共享实例。
        /// </summary>
        private readonly ConcurrentDictionary<HttpHandlerCacheKey, Lazy<LifetimeHttpHandler>> httpHandlerLazyCache = new();


        /// <summary>
        /// HttpClient工厂
        /// </summary>
        /// <param name="domainResolver"></param>
        public HttpClientFactory(IDomainResolver domainResolver, GitHubConnectionStatus gitHubConnectionStatus, ILoggerFactory loggerFactory)
        {
            this.domainResolver = domainResolver;
            this.gitHubConnectionStatus = gitHubConnectionStatus;
            this.handlerLogger = loggerFactory.CreateLogger<HttpClientHandler>();
        }

        /// <summary>
        /// 创建httpClient
        /// </summary>
        /// <param name="domain"></param>
        /// <param name="domainConfig"></param>
        /// <returns></returns>
        public HttpClient CreateHttpClient(string domain, DomainConfig domainConfig)
        {
            var cacheKey = new HttpHandlerCacheKey(domain, domainConfig);
            var lifetimeHttpHandler = this.httpHandlerLazyCache.GetOrAdd(cacheKey, CreateLifetimeHttpHandlerLazy).Value;
            return new HttpClient(lifetimeHttpHandler, disposeHandler: false);

            Lazy<LifetimeHttpHandler> CreateLifetimeHttpHandlerLazy(HttpHandlerCacheKey cacheKey)
            {
                return new Lazy<LifetimeHttpHandler>(() => this.CreateLifetimeHttpHandler(cacheKey, this.initialHandlerLifetime), true);
            }
        }

        /// <summary>
        /// 创建LifetimeHttpHandler
        /// </summary>
        /// <param name="cacheKey"></param>
        /// <param name="lifetime"></param>
        /// <returns></returns>
        private LifetimeHttpHandler CreateLifetimeHttpHandler(HttpHandlerCacheKey cacheKey, TimeSpan lifetime)
        {
            return new LifetimeHttpHandler(this.domainResolver, cacheKey, lifetime, this.OnLifetimeHttpHandlerDeactivate,
                this.handlerLogger, this.gitHubConnectionStatus);
        }

        /// <summary>
        /// 当有httpHandler失效时
        /// </summary>
        /// <param name="lifetimeHttpHandler">httpHandler</param>
        private void OnLifetimeHttpHandlerDeactivate(LifetimeHttpHandler lifetimeHttpHandler)
        {
            var cacheKey = lifetimeHttpHandler.CacheKey;
            // 新请求取替代实例。旧实例交给清理器，等待持有它的客户端释放引用。
            this.httpHandlerLazyCache[cacheKey] = CreateLifetimeHttpHandlerLazy(cacheKey);
            this.httpHandlerCleaner.Add(lifetimeHttpHandler);

            Lazy<LifetimeHttpHandler> CreateLifetimeHttpHandlerLazy(HttpHandlerCacheKey cacheKey)
            {
                return new Lazy<LifetimeHttpHandler>(() => this.CreateLifetimeHttpHandler(cacheKey, this.replacementHandlerLifetime), true);
            }
        }
    }
}
