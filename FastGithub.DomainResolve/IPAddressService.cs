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
                    // 【v2.6.15 P0-2】零值 = "从未探测成功"，不是"最快"。
                    // 旧实现把 <=0 转成 1ms，让未验证 IP 排在已验证 IP 之前；
                    // 同时兼容旧版落盘文件里残留的 elapsed=0 条目（直接跳过其耗时回填，
                    // 该 IP 仍作为候选存在，只是不再被伪装成最优）。
                    if (item.Elapsed <= TimeSpan.Zero)
                    {
                        continue;
                    }
                    this.addressElapsedCache.Set(ipEndPoint, new AddressElapsed(item.Address, item.Elapsed), this.seededElapsedExpiration);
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

            // 【v2.6.12 B1】GitHub 官方 meta 段扩充候选池。
            // DNS 对 github.com 常态只回 1 条 A 记录（v2.6.9 实测），候选池=1 是单点：
            // 该 IP 一旦被阻断，域名瞬时不可用且无替代。官方 web/api 段已验证覆盖
            // github.com 真实 IP，从段内采样补充候选，走同一套握手竞速+健康度筛选。
            // hostsOnly 轮次不扩充（那是"仅 hosts 源"语义，DNS 结果都不参与）；
            // 采样失败/未取到数据时静默返回空，不影响主链路。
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

            // 探测全部超时（多为"网络慢"而非"IP坏"，见上方 connectTimeout 已放宽到 10s）：
            // 不立即判死刑。把所有候选交回上层，由 live connect（同样 10s 预算）再试一次，
            // 否则一个慢网络瞬间就会变成"找不到任何可成功连接的IP"。
            if (connectable.Length == 0)
            {
                connectable = addressElapseds;
            }

            // 被拉黑的IP直接剔除；若全部被拉黑则退化为按健康度排序，保证不会无IP可用
            var healthy = connectable
                .Where(item => this.healthTracker.IsBlacklisted(host, item.Address) == false)
                .ToArray();

            var candidates = healthy.Length > 0 ? healthy : connectable;

            // 【v2.6.9】把候选池大小回填给健康度跟踪器。
            // 池大小决定"拉黑一个 IP 的代价"：池 ≥2 时拉黑一个只损失 1/2 冗余，
            // 池 =1 时拉黑等于**整个域名瞬时不可用**（实测 github.com 常态就是 1 个候选，
            // 因为 GitHub 权威 DNS 对它只返 1 条 A 记录）。
            // 必须让跟踪器知道这个数字，才能对单 IP 域名用更严的失败阈值与更短的拉黑时长。
            this.healthTracker.SetPoolSize(host, candidates.Length);

            // 健康度优先于时延：一个"握手快但连不通"的IP毫无价值（dev-sidecar 的 doRank 思路）
            return candidates
                .OrderBy(item => this.healthTracker.GetPenalty(host, item.Address))
                .ThenBy(item => item.Elapsed)
                .Select(item => item.Address)
                .ToArray();
        }


        /// <summary>
        /// 取当前域名生效的探测预算：优先按域名配置的 ConnectTimeout，否则用默认值。
        /// 与 HttpClientHandler 的建连预算保持一致，避免探测把"慢但可用"的IP判死。
        /// </summary>
        private TimeSpan GetConnectBudget(string host)
        {
            return this.fastGithubConfig.TryGetDomainConfig(host, out var domainConfig) && domainConfig?.ConnectTimeout != null
                ? domainConfig.ConnectTimeout.Value
                : this.defaultConnectTimeout;
        }

        /// <summary>
        /// 【v2.6.15 P0-2】零值语义判定（纯函数，供 PersistencePolicySelfTest 自检）：
        /// elapsed <= 0 表示"从未探测成功"，绝不能当作有效耗时参与排序或落盘。
        /// 历史缺陷：Seed 把 0 转成 1ms → 未验证 IP 排到队首（实测 26/180 个）。
        /// </summary>
        internal static bool IsVerifiedElapsed(TimeSpan elapsed) => elapsed > TimeSpan.Zero;

        /// <summary>
        /// 取当前域名生效的探测预算：优先按域名配置的 ConnectTimeout，否则用默认值。
        /// 【为何这里只做 TCP 握手，不做 TLS 握手】
        /// 早期版本在探测阶段也完成一次真实 TLS 握手，想借此淘汰"TCP 通但 TLS 被阻断"的IP。
        /// 但本方法是**后台每秒轮询**的高频路径（见 DomainResolveHostedService.testPeriodTimeSpan），
        /// 每个候选IP 每次探测都会惊扰出一个完整 TLS 会话，随后立刻 Dispose。
        /// 几十个候选 IP 并发如此，在GitHub 边缘节点看来与端口扫描/攻击流量高度相似，
        /// 是「日志正常但反复被阻断」的直接成因之一——恰好违背了探测本想达到的目的。
        /// <para>
        /// TLS 层可用性交由真实请求路径判定：HttpClientHandler.ConnectAsync 在建连时本就做
        /// 完整 TLS 握手，且只在该IP真正被选中时才发生；配合 IpHealthTracker 的成败反馈，
        /// "握手快但用不了"的IP 会在少数几次真实请求后自然降权，无需在后台重复试探。
        /// 后台探测只负责给出轻量的相对时延，TCP 三次握手的开销与风控特征都远低于 TLS。
        /// </para>
        /// </summary>
        /// <param name="endPoint"></param>
        /// <param name="host">域名</param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        private async Task<AddressElapsed> GetAddressElapsedAsync(IPEndPoint endPoint, string host, CancellationToken cancellationToken)
        {
            // 已知被拉黑的 IP 直接跳过探测：否则每轮测速仍会对它发起一次 TCP(/TLS) 握手，
            // 对已确认不可用的目标持续产生无效连接，既浪费又增加被对端风控注意的概率。
            // 全部候选都被拉黑时，上层仍会回退到"强制试一轮"，恢复路径不受影响。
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
