using FastGithub.Configuration;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace FastGithub.DomainResolve
{
    /// <summary>
    /// IP服务
    /// 域名IP关系缓存10分钟
    /// IPEndPoint时延缓存5分钟
    /// IPEndPoint连接超时10秒
    /// </summary>
    sealed class IPAddressService
    {
        private record DomainAddress(string Domain, IPAddress Address);
        private readonly TimeSpan domainAddressExpiration = TimeSpan.FromMinutes(10d);
        private readonly IMemoryCache domainAddressCache = new MemoryCache(Options.Create(new MemoryCacheOptions()));

        private record AddressElapsed(IPAddress Address, TimeSpan Elapsed);
        private readonly TimeSpan problemElapsedExpiration = TimeSpan.FromMinutes(1d);
        private readonly TimeSpan normalElapsedExpiration = TimeSpan.FromMinutes(5d);

        /// <summary>
        /// 【v2.6.14 P0】启动时装载的"持久化探测结果"有效期。
        /// <para>
        /// 取 2 分钟：只用于填补"进程刚起来、还没做任何真实探测"的空窗，
        /// 让首个请求不必等一轮 15s 建连预算就能拿到候选IP；
        /// 2 分钟后自然过期，由后台测速用真实探测结果覆盖，
        /// 避免一份隔夜的旧 RTT 长期压制真实排序。
        /// </para>
        /// </summary>
        private readonly TimeSpan seededElapsedExpiration = TimeSpan.FromMinutes(2d);
        // 默认探测（TCP+TLS）预算。跨境链路 RTT 差异极大：github.com 交互请求常 ~5s，
        // 而 raw/codeload 等大文件域名单条响应曾达 12s+。默认值仅作兜底，
        // 具体域名可用 DomainConfig.ConnectTimeout 覆盖（见 appsettings.github.json）。
        private readonly TimeSpan defaultConnectTimeout = TimeSpan.FromSeconds(15d);
        private readonly IMemoryCache addressElapsedCache = new MemoryCache(Options.Create(new MemoryCacheOptions()));

        private readonly DnsClient dnsClient;
        private readonly HostsService hostsService;
        private readonly IpHealthTracker healthTracker;
        private readonly FastGithubConfig fastGithubConfig;
        private readonly MetaIpRangesService metaRanges;

        /// <summary>
        /// IP服务
        /// </summary>
        /// <param name="dnsClient"></param>
        /// <param name="hostsService"></param>
        /// <param name="healthTracker"></param>
        /// <param name="metaRanges"></param>
        /// <param name="fastGithubConfig"></param>
        public IPAddressService(DnsClient dnsClient, HostsService hostsService, IpHealthTracker healthTracker, MetaIpRangesService metaRanges, FastGithubConfig fastGithubConfig)
        {
            this.dnsClient = dnsClient;
            this.hostsService = hostsService;
            this.healthTracker = healthTracker;
            this.metaRanges = metaRanges;
            this.fastGithubConfig = fastGithubConfig;
        }

        /// <summary>
        /// 清空IP缓存，强制后续重新解析与测速
        /// </summary>
        public void ClearCache()
        {
            (this.domainAddressCache as MemoryCache)?.Compact(1.0);
            (this.addressElapsedCache as MemoryCache)?.Compact(1.0);
        }

        /// <summary>
        /// 【v2.6.14 P0】用上次运行落盘的候选IP预热缓存。
        /// <para>
        /// 两个缓存都必须回填，缺一不可：
        ///   1) <c>domainAddressCache</c>：<see cref="GetAddressesAsync"/> 只把"解析结果仍在
        ///      有效期内"的历史IP纳入候选，不回填的话持久化IP会被当场丢掉；
        ///   2) <c>addressElapsedCache</c>：不回填就会在首个请求路径上对每个候选做一次
        ///      真实 TCP 探测（单域名最长 15s），等于把启动空窗从"没有IP"换成"有IP但要等探测"。
        /// </para>
        /// <para>
        /// 已存在的缓存项不覆盖：真实探测结果永远优先于落盘的旧值。
        /// </para>
        /// </summary>
        /// <param name="endPoint">域名节点</param>
        /// <param name="addresses">持久化的候选IP</param>
        public void Seed(DnsEndPoint endPoint, IReadOnlyList<PersistedAddress> addresses)
        {
            foreach (var item in addresses)
            {
                if (IpAddressFilter.IsInvalid(item.Address))
                {
                    continue;
                }

                var domainAddress = new DomainAddress(endPoint.Host, item.Address);
                if (this.domainAddressCache.TryGetValue(domainAddress, out _) == false)
                {
                    this.domainAddressCache.Set(domainAddress, default(object), this.domainAddressExpiration);
                }

                var ipEndPoint = new IPEndPoint(item.Address, endPoint.Port);
                if (this.addressElapsedCache.TryGetValue<AddressElapsed>(ipEndPoint, out _) == false)
                {
                    var elapsed = item.Elapsed <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1d) : item.Elapsed;
                    this.addressElapsedCache.Set(ipEndPoint, new AddressElapsed(item.Address, elapsed), this.seededElapsedExpiration);
                }
            }
        }

        /// <summary>
        /// 【v2.6.14 P0】取某候选IP当前已知的探测耗时，供落盘使用。
        /// </summary>
        /// <param name="endPoint">域名节点</param>
        /// <param name="address">IP</param>
        /// <param name="elapsed">耗时</param>
        /// <returns>是否存在有效探测结果</returns>
        public bool TryGetElapsed(DnsEndPoint endPoint, IPAddress address, out TimeSpan elapsed)
        {
            if (this.addressElapsedCache.TryGetValue<AddressElapsed>(new IPEndPoint(address, endPoint.Port), out var item) &&
                item.Elapsed < TimeSpan.MaxValue)
            {
                elapsed = item.Elapsed;
                return true;
            }

            elapsed = TimeSpan.Zero;
            return false;
        }


        /// <summary>
        /// 并行获取可连接的IP
        /// </summary>
        /// <param name="dnsEndPoint"></param>
        /// <param name="oldAddresses"></param>
        /// <param name="hostsOnly">是否仅使用在线hosts源提供的IP（不发起DNS查询）</param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        public async Task<IPAddress[]> GetAddressesAsync(DnsEndPoint dnsEndPoint, IEnumerable<IPAddress> oldAddresses, bool hostsOnly, CancellationToken cancellationToken)
        {
            var ipEndPoints = new HashSet<IPEndPoint>();

            // 历史未过期的IP节点（手动刷新、hosts源覆盖的域名均不保留历史DNS结果）
            if (hostsOnly == false && this.hostsService.IsCovered(dnsEndPoint.Host) == false)
            {
                foreach (var address in oldAddresses)
                {
                    var domainAddress = new DomainAddress(dnsEndPoint.Host, address);
                    if (this.domainAddressCache.TryGetValue(domainAddress, out _))
                    {
                        ipEndPoints.Add(new IPEndPoint(address, dnsEndPoint.Port));
                    }
                }
            }

            // 新解析出的IP节点
            await foreach (var address in this.dnsClient.ResolveAsync(dnsEndPoint, fastSort: false, cancellationToken, hostsOnly))
            {
                ipEndPoints.Add(new IPEndPoint(address, dnsEndPoint.Port));
                var domainAddress = new DomainAddress(dnsEndPoint.Host, address);
                this.domainAddressCache.Set(domainAddress, default(object), this.domainAddressExpiration);
            }

            // 自动轮次可以从 GitHub 官方 meta 地址段采样补位，统一进入 TCP 探测和健康度排序。
            if (hostsOnly == false)
            {
                var sampled = this.metaRanges.TrySampleCandidates(
                    dnsEndPoint.Host,
                    ipEndPoints.Select(item => item.Address).ToArray());
                foreach (var address in sampled)
                {
                    // 采样候选是探索性的：不写入 domainAddressCache（避免不可用IP长期占据历史缓存）
                    ipEndPoints.Add(new IPEndPoint(address, dnsEndPoint.Port));
                }
            }

            if (ipEndPoints.Count == 0)
            {
                return Array.Empty<IPAddress>();
            }

            var host = dnsEndPoint.Host;
            var addressElapsedTasks = ipEndPoints.Select(item => this.GetAddressElapsedAsync(item, host, cancellationToken));
            var addressElapseds = await Task.WhenAll(addressElapsedTasks);

            var connectable = addressElapseds
                .Where(item => item.Elapsed < TimeSpan.MaxValue)
                .ToArray();

            // 本轮没有 TCP 探测成功时保留候选，交给真实请求继续尝试。
            if (connectable.Length == 0)
            {
                connectable = addressElapseds;
            }

            // 被拉黑的IP直接剔除；若全部被拉黑则退化为按健康度排序，保证不会无IP可用
            var healthy = connectable
                .Where(item => this.healthTracker.IsBlacklisted(host, item.Address) == false)
                .ToArray();

            var candidates = healthy.Length > 0 ? healthy : connectable;

            // 健康度跟踪按候选数选择拉黑策略，单候选池允许更多连续失败。
            this.healthTracker.SetPoolSize(host, candidates.Length);

            // 健康度优先于时延：一个"握手快但连不通"的IP毫无价值（dev-sidecar 的 doRank 思路）
            return candidates
                .OrderBy(item => this.healthTracker.GetPenalty(host, item.Address))
                .ThenBy(item => item.Elapsed)
                .Select(item => item.Address)
                .ToArray();
        }


        /// <summary>
        /// 后台单次 TCP 探测的预算，优先使用域名设置，回退到探测默认值。
        /// </summary>
        private TimeSpan GetConnectBudget(string host)
        {
            return this.fastGithubConfig.TryGetDomainConfig(host, out var domainConfig) && domainConfig?.ConnectTimeout != null
                ? domainConfig.ConnectTimeout.Value
                : this.defaultConnectTimeout;
        }

        /// <summary>
        /// 复用未过期的探测耗时，或建立 TCP 连接并计时。TLS 由真实 HTTPS 请求阶段处理。
        /// </summary>
        /// <param name="endPoint"></param>
        /// <param name="host">域名</param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        private async Task<AddressElapsed> GetAddressElapsedAsync(IPEndPoint endPoint, string host, CancellationToken cancellationToken)
        {
            // 后台跳过已拉黑的地址。全池都被过滤时，在线建连仍可作兜底尝试。
            if (this.healthTracker.IsBlacklisted(host, endPoint.Address))
            {
                return new AddressElapsed(endPoint.Address, TimeSpan.MaxValue);
            }

            if (this.addressElapsedCache.TryGetValue<AddressElapsed>(endPoint, out var addressElapsed))
            {
                return addressElapsed;
            }

            var connectBudget = this.GetConnectBudget(host);
            var stopWatch = Stopwatch.StartNew();
            try
            {
                using var timeoutTokenSource = new CancellationTokenSource(connectBudget);
                using var linkedTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutTokenSource.Token);
                using var socket = new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                await socket.ConnectAsync(endPoint, linkedTokenSource.Token);

                addressElapsed = new AddressElapsed(endPoint.Address, stopWatch.Elapsed);
                return this.addressElapsedCache.Set(endPoint, addressElapsed, this.normalElapsedExpiration);
            }
            catch (Exception ex)
            {
                cancellationToken.ThrowIfCancellationRequested();

                addressElapsed = new AddressElapsed(endPoint.Address, TimeSpan.MaxValue);
                var expiration = IsLocalNetworkProblem(ex) ? this.problemElapsedExpiration : this.normalElapsedExpiration;
                return this.addressElapsedCache.Set(endPoint, addressElapsed, expiration);
            }
            finally
            {
                stopWatch.Stop();
            }
        }

        /// <summary>
        /// 是否为本机网络问题
        /// </summary>
        /// <param name="ex"></param>
        /// <returns></returns>
        private static bool IsLocalNetworkProblem(Exception ex)
        {
            if (ex is not SocketException socketException)
            {
                return false;
            }

            var code = socketException.SocketErrorCode;
            return code == SocketError.NetworkDown || code == SocketError.NetworkUnreachable;
        }
    }
}
