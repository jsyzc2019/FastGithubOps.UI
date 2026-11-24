using FastGithub.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;

namespace FastGithub.PacketIntercept
{
    /// <summary>
    /// tcp拦截后台服务
    /// </summary>
    [SupportedOSPlatform("windows")]
    sealed class TcpInterceptHostedService : BackgroundService
    {
        private readonly IEnumerable<ITcpInterceptor> tcpInterceptors;
        private readonly ILogger<TcpInterceptHostedService> logger;
        private readonly int httpProxyPort;

        /// <summary>
        /// tcp拦截后台服务
        /// </summary>
        /// <param name="tcpInterceptors"></param>
        /// <param name="logger"></param>
        /// <param name="options"></param>
        public TcpInterceptHostedService(
            IEnumerable<ITcpInterceptor> tcpInterceptors,
            ILogger<TcpInterceptHostedService> logger,
            IOptions<FastGithubOptions> options)
        {
            this.tcpInterceptors = tcpInterceptors;
            this.logger = logger;

            // 读实际配置端口，而不是硬编码常量：降级提示必须与真实配置一致
            this.httpProxyPort = options.Value.HttpProxyPort;
        }

        /// <summary>
        /// 并行运行需要改写回环端口的 TCP 拦截器。
        /// </summary>
        /// <param name="stoppingToken"></param>
        /// <returns></returns>
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var requiredInterceptors = this.tcpInterceptors.Where(item => item.NeedsIntercept).ToArray();
            PacketInterceptRuntimeState.Tracker.ConfigureTcpRedirects(requiredInterceptors.Length);
            if (requiredInterceptors.Length == 0)
            {
                return;
            }

            var degradationTipLogged = 0;
            var tasks = requiredInterceptors.Select(item => this.RunInterceptorAsync(item, stoppingToken, () =>
            {
                if (Interlocked.Exchange(ref degradationTipLogged, 1) == 0)
                {
                    this.LogDegradationHint();
                }
            }));

            await Task.WhenAll(tasks);
            PacketInterceptRuntimeState.Tracker.MarkTcpStopped();
        }

        /// <summary>
        /// 独立运行单个 TCP 端口改写拦截器：
        /// 原实现直接 await Task.WhenAll，若其中 1 个拦截器打开 WinDivert 失败而其它仍在循环，
        /// 失败会被 WhenAll 无限期掩盖、既不打日志也不上报降级态；独立捕获后可立即感知局部失效。
        /// </summary>
        private async Task RunInterceptorAsync(ITcpInterceptor interceptor, CancellationToken stoppingToken, Action logHintOnce)
        {
            try
            {
                await interceptor.InterceptAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 995)
            {
            }
            catch (Exception ex)
            {
                // 单个端口改写失败只记录降级状态。其他 TCP 拦截器和 DNS 拦截继续运行。
                PacketInterceptRuntimeState.Tracker.MarkTcpInterceptorDegraded(interceptor.Name, ex.Message);
                this.logger.LogError(ex, $"tcp拦截器 {interceptor.Name} 异常，透明拦截模式已失效");
                logHintOnce();
            }
        }

        private void LogDegradationHint()
        {
            // 只有端口通过预检并登记为正向代理时，才提示用户配置系统代理。
            var listenedPort = HttpProxyRuntimeState.ListenedPort;
            if (listenedPort != null)
            {
                this.logger.LogWarning(
                    $"请将系统代理设置为 http://127.0.0.1:{listenedPort} 后继续使用（PAC地址见启动日志）");
            }
            else
            {
                this.logger.LogWarning(
                    $"正向代理也未启动（tcp端口{this.httpProxyPort}被占用），" +
                    $"请修改配置文件中 {nameof(FastGithubOptions.HttpProxyPort)} 换一个空闲端口后重启");
            }
        }
    }
}
