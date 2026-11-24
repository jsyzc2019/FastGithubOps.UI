using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace FastGithub.DomainResolve
{
    /// <summary>
    /// 域名解析后台服务
    /// </summary>
    sealed class DomainResolveHostedService : BackgroundService
    {
        /// <summary>
        /// 测速周期（秒）。提为常量供 CandidatePolicySelfTest 断言下界，
        /// 防止将来被误改回 1 秒而把 A1 的收益悄悄抹掉。
        /// </summary>
        internal const int TEST_PERIOD_SECONDS = 60;

        private readonly DnscryptProxy dnscryptProxy;
        private readonly IDomainResolver domainResolver;
        private readonly HostsService hostsService;
        private readonly ILogger<DomainResolveHostedService> logger;
        private readonly TimeSpan dnscryptProxyInitDelay = TimeSpan.FromSeconds(5d);
        /// <summary>
        /// 每轮候选测速和可选的 hosts 刷新结束后，等待 60 秒再进入下一轮。
        /// 请求失败触发的主动恢复走独立路径。
        /// </summary>
        private readonly TimeSpan testPeriodTimeSpan = TimeSpan.FromSeconds(TEST_PERIOD_SECONDS);
        private readonly TimeSpan hostsRefreshPeriodTimeSpan = TimeSpan.FromHours(1d);

        /// <summary>
        /// 域名解析后台服务
        /// </summary>
        /// <param name="dnscryptProxy"></param>
        /// <param name="domainResolver"></param>
        /// <param name="hostsService"></param>
        public DomainResolveHostedService(
            DnscryptProxy dnscryptProxy,
            IDomainResolver domainResolver,
            HostsService hostsService,
            ILogger<DomainResolveHostedService> logger)
        {
            this.dnscryptProxy = dnscryptProxy;
            this.domainResolver = domainResolver;
            this.hostsService = hostsService;
            this.logger = logger;
        }

        /// <summary>
        /// 后台任务
        /// </summary>
        /// <param name="stoppingToken"></param>
        /// <returns></returns>
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                await this.dnscryptProxy.StartAsync(stoppingToken);
                await Task.Delay(dnscryptProxyInitDelay, stoppingToken);

                var lastHostsRefresh = default(DateTime);
                while (stoppingToken.IsCancellationRequested == false)
                {
                    await this.domainResolver.TestSpeedAsync(stoppingToken);

                    // 周期性刷新在线hosts源
                    if (DateTime.Now - lastHostsRefresh >= this.hostsRefreshPeriodTimeSpan)
                    {
                        lastHostsRefresh = DateTime.Now;
                        await this.hostsService.RefreshAsync(stoppingToken);
                    }

                    await Task.Delay(this.testPeriodTimeSpan, stoppingToken);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "域名解析异常");
            }
        }

        /// <summary>
        /// 停止服务
        /// </summary>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        public override Task StopAsync(CancellationToken cancellationToken)
        {
            this.dnscryptProxy.Stop();
            return base.StopAsync(cancellationToken);
        }
    }
}
