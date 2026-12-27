using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace FastGithub.DomainResolve
{
    /// <summary>
    /// 域名解析器
    /// </summary> 
    sealed class DomainResolver : IDomainResolver
    {
        private const int MAX_IP_COUNT = 3;

        /// <summary>
        /// 刷新时合并候选的上限（新结果优先 + 旧结果去重追加）。
        /// <para>【v2.6.13 A2】借鉴上游 v2.4.2：刷新直接覆盖旧候选会让探测抖动时的
        /// 单点结果把候选池从多个缩成 1 个，"更新IP 后反而打不开"。
        /// 8 是上游实测值：足够冗余，又不至于让每轮测速对过多 IP 发起连接。</para>
        /// </summary>
        internal const int MAX_MERGED_ADDRESS_COUNT = 8;

        /// <summary>
        /// 合并新旧候选IP：新结果优先，旧结果中未重复的追加在后，上限 <see cref="MAX_MERGED_ADDRESS_COUNT"/>。
        /// <para>纯函数，由 CandidatePolicySelfTest 钉死"不塌缩/去重/上限"三条性质。</para>
        /// </summary>
        internal static IPAddress[] MergeAddresses(IPAddress[] newAddresses, IEnumerable<IPAddress> oldAddresses)
        {
            if (oldAddresses == null)
            {
                return newAddresses;
            }

            var merged = new List<IPAddress>(newAddresses.Length + MAX_MERGED_ADDRESS_COUNT);
            var exists = new HashSet<IPAddress>();

            foreach (var address in newAddresses)
            {
                if (merged.Count >= MAX_MERGED_ADDRESS_COUNT)
                {
                    break;
                }
                if (exists.Add(address))
                {
                    merged.Add(address);
                }
            }

            foreach (var address in oldAddresses)
            {
                if (merged.Count >= MAX_MERGED_ADDRESS_COUNT)
                {
                    break;
                }
                if (exists.Add(address))
                {
                    merged.Add(address);
                }
            }

            return merged.ToArray();
        }

        /// <summary>
        /// 把最近连接成功的 IP 提到候选首位（成功 IP 记忆）。
        /// <para>
        /// 【v2.6.13 A4】借鉴上游 v2.4.4：浏览器打开一个页面会并发几十个请求，
        /// 每个新连接都从头逐个试候选 IP，落到坏 IP 的请求白等一次超时，页面整体卡住。
        /// 若地址不在候选列表中则原样返回（不引入新 IP）。
        /// </para>
        /// </summary>
        internal static IPAddress[] ReorderWithFirst(IPAddress[] addresses, IPAddress first)
        {
            if (addresses.Length <= 1 || addresses[0].Equals(first))
            {
                return addresses;
            }
            if (Array.IndexOf(addresses, first) < 0)
            {
                return addresses;
            }

            var reordered = new IPAddress[addresses.Length];
            reordered[0] = first;
            var index = 1;
            foreach (var address in addresses)
            {
                if (address.Equals(first) == false)
                {
                    reordered[index++] = address;
                }
            }
            return reordered;
        }

        /// <summary>
        /// 单个域名因IP被拉黑而触发重选的最小间隔
        /// <para>
        /// 取 10 秒（原 30 秒）：本值与「拉黑判定 + 拉黑时长」串联构成恢复时延。
        /// 用户实测反馈被阻断后恢复偏慢，而 DoH 正缓存已有 10 分钟，
        /// 短时间内重复重解析并不会拿到新 IP，只会空转并推迟真正的重选。
        /// 10 秒足以给「坏 IP 让位 + 新 IP 顶上」留出空间，又不会把恢复拖到分钟级。
        /// </para>
        /// </summary>
        private static readonly TimeSpan REFRESH_COOLDOWN = TimeSpan.FromSeconds(10d);

        private readonly ConcurrentDictionary<string, DateTime> refreshCooldown = new();
        private readonly DnsClient dnsClient;
        private readonly PersistenceService persistence;
        private readonly IPAddressService addressService;
        private readonly HostsService hostsService;
        private readonly IpHealthTracker healthTracker;
        private readonly ILogger<DomainResolver> logger;
        private readonly ConcurrentDictionary<DnsEndPoint, IPAddress[]> dnsEndPointAddress = new();

        /// <summary>
        /// 解析测速的并发上限
        /// <para>
        /// 取 8：既能把"串行排队"从分钟级压到秒级（实测 9 分钟 -> 数秒），
        /// 又不会像无节制并发那样在启动瞬间对几十个域名同时建连而更像攻击流量。
        /// 每个域名内部的候选IP仍由 IPAddressService 自行串行探测，此处只限"域名间"并发。
        /// </para>
        /// </summary>
        private readonly SemaphoreSlim speedSemaphore = new(8, 8);

        /// <summary>
        /// 【v2.6.14 P0】冷启动（第一轮）测速的域名并发上限。
        /// <para>
        /// 取 3（稳态为 8）。稳态并发是安全的：候选IP 已就位、DoH 端点各自有 RTT 样本。
        /// 但进程刚起来时，22 个域名 × A/AAAA 会**同时**打向 5 个 DoH 端点，
        /// 端点失败阈值按"次数"累计且不区分并发 —— 实测 11-15 18:20（v2.6.13 重启后 15 秒）
        /// 有 3 个端点在 200 毫秒内接连熔断（18:20:45.046 / .249 / .250），
        /// 另 2 个在 11 秒后（:56，正好是 12s 超时到点）熔断；随后所有解析只能回落到
        /// 明文 DNS（本网络下 TCP:53 是"假可达"），请求整齐地卡在 25s 超时。
        /// 首轮降到 3 路后，端点始终有请求成功，熔断计数自然清零。
        /// </para>
        /// </summary>
        internal const int COLD_START_CONCURRENCY = 3;

        private readonly SemaphoreSlim coldStartSemaphore = new(COLD_START_CONCURRENCY, COLD_START_CONCURRENCY);

        /// <summary>
        /// 已执行的测速轮次：0 表示尚未完成首轮（冷启动保护生效中）
        /// </summary>
        private int testRound;

        /// <summary>
        /// 候选池是否有变化待落盘（0/1，用 Interlocked 交换）
        /// </summary>
        private int stateDirty;

        /// <summary>
        /// 【v2.6.14 P0】落盘最小间隔。
        /// <para>
        /// 候选池变化可能很频繁（失败重选会触发 RefreshAsync），
        /// 但落盘只为"下次启动不空窗"服务，没必要每次变化都写文件。
        /// </para>
        /// </summary>
        private static readonly TimeSpan minSaveInterval = TimeSpan.FromSeconds(30d);

        private DateTime lastSavedUtc = DateTime.MinValue;

        /// <summary>
        /// 域名解析器
        /// </summary>
        /// <param name="dnsClient"></param>
        /// <param name="persistence"></param>
        /// <param name="addressService"></param>
        /// <param name="hostsService"></param>
        /// <param name="healthTracker"></param>
        /// <param name="logger"></param>
        public DomainResolver(
            DnsClient dnsClient,
            PersistenceService persistence,
            IPAddressService addressService,
            HostsService hostsService,
            IpHealthTracker healthTracker,
            ILogger<DomainResolver> logger)
        {
            this.dnsClient = dnsClient;
            this.persistence = persistence;
            this.addressService = addressService;
            this.hostsService = hostsService;
            this.healthTracker = healthTracker;
            this.logger = logger;

            // 【v2.6.14 P0】装载上次运行落盘的候选IP：重启瞬间候选池不再为空。
            // 旧实现只从文件里恢复 host:port，把地址数组一律填成空数组，
            // 于是每个域名的首个请求都必须等一整轮 hosts -> DoH -> 明文DNS 解析，
            // 期间任何请求都是 "找不到任何可成功连接的IP"（实测占 502 的 12%）。
            var persistedEndPoints = persistence.ReadEndPoints();
            var persistedAddressCount = 0;
            foreach (var item in persistedEndPoints)
            {
                if (item.Addresses.Count == 0)
                {
                    this.dnsEndPointAddress.TryAdd(item.EndPoint, Array.Empty<IPAddress>());
                    continue;
                }

                var addresses = new IPAddress[item.Addresses.Count];
                for (var i = 0; i < item.Addresses.Count; i++)
                {
                    addresses[i] = item.Addresses[i].Address;
                }
                this.dnsEndPointAddress[item.EndPoint] = addresses;
                this.addressService.Seed(item.EndPoint, item.Addresses);
                persistedAddressCount += addresses.Length;
            }

            if (persistedEndPoints.Count > 0)
            {
                this.logger.LogInformation(
                    $"已装载 {persistedEndPoints.Count} 个域名的历史候选IP（共 {persistedAddressCount} 个），重启不再空窗");
            }
        }

        /// <summary>
        /// 解析域名
        /// </summary>
        /// <param name="endPoint">节点</param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        public async IAsyncEnumerable<IPAddress> ResolveAsync(DnsEndPoint endPoint, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (this.dnsEndPointAddress.TryGetValue(endPoint, out var addresses) && addresses.Length > 0)
            {
                foreach (var address in addresses)
                {
                    yield return address;
                }
            }
            else
            {
                if (this.dnsEndPointAddress.TryAdd(endPoint, Array.Empty<IPAddress>()))
                {
                    // 【v2.6.14 P0】不再在请求路径上直接写盘（旧实现每次都全量序列化，
                    // 首个请求要为磁盘 IO 让路）；只标脏，由下一轮测速统一落盘。
                    Volatile.Write(ref this.stateDirty, 1);
                }

                // 【关键修复】按需解析的结果必须回写缓存。
                // 原实现只把地址 yield 给调用方就丢弃了，导致两个连带问题：
                //   1) 同一域名的每个请求都要重走一遍完整解析链
                //      （实测 v2.6.2 日志中 api.github.com 在 60 秒内被 DoH 解析 15 次）；
                //   2) 更糟的是 DnsClient 内部按 (dns, 域名) 加了互斥信号量，
                //      后台 TestSpeed 正在解析该域名时，真实请求只能排队等它做完，
                //      25s 请求预算被后台测速白白吃掉 -> 504。
                // 回写后，首个成功请求即让该域名对全进程生效，
                // 后台测速退化为"排序优化"，不再与真实请求争抢。
                var resolved = new List<IPAddress>();
                await foreach (var address in this.dnsClient.ResolveAsync(endPoint, fastSort: true, cancellationToken))
                {
                    resolved.Add(address);
                    yield return address;
                }

                if (resolved.Count > 0)
                {
                    this.dnsEndPointAddress[endPoint] = resolved.ToArray();
                    Volatile.Write(ref this.stateDirty, 1);
                }
            }
        }

        /// <summary>
        /// 对所有节点进行测速
        /// </summary>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        public Task TestSpeedAsync(CancellationToken cancellationToken = default)
        {
            return this.TestSpeedAsync(hostsOnly: false, cancellationToken);
        }

        /// <summary>
        /// 对所有节点进行测速
        /// </summary>
        /// <param name="hostsOnly">是否仅使用在线hosts源提供的IP</param>
        /// <param name="cancellationToken"></param>
        /// <returns>参与测速的域名数量与测速后可用的IP数量</returns>
        private async Task<(int DomainCount, int AddressCount)> TestSpeedAsync(bool hostsOnly, CancellationToken cancellationToken)
        {
            // 【关键修复】原实现是串行 await 循环，而排序键是 Value.Length（当前IP数）。
            // 启动时几乎所有域名的持久化IP都是空数组，全部并列 Length=0，
            // github.com 往往排到队尾；而每个域名的解析要串行走
            // hosts源 -> DoH(多端点, 每个 perRequestTimeout 12s) -> 明文DNS(逐个, 每个 4s)，
            // 单域名最坏可耗 30s+。于是 github.com 的首次解析被推迟到启动后 9 分钟才完成，
            // 这期间它没有任何候选IP，所有请求直接耗尽 Timeout 预算 -> 504。
            // 实测：19:24 启动 -> 19:24~19:33 共 58 条 504 -> 19:33:43 首次解析成功 -> 504 归零。
            //
            // 改为受控并发（默认 8 路）。要点：
            //   1) 仍然优先处理"当前无IP"的域名，保证它们最先拿到候选（保留原排序意图）；
            //   2) 用 SemaphoreSlim 限流，避免一次性对所有域名并发建连被判定为攻击流量
            //      （这正是 RefreshAsync 注释里反复强调要防的探测风暴）；
            //   3) 单个域名失败只记录并继续，不能拖垮整轮 —— 原串行版本一个域名卡住就全线停摆；
            //   4) 并发写 dnsEndPointAddress 是安全的：该字典是 ConcurrentDictionary，
            //      且每格只由一个任务写。
            //
            // 【v2.6.11】返回真实计数，供 /refresh-ip 回报"刷了多少域名、剩多少可用IP"。
            var domainCount = 0;
            var addressCount = 0;

            // 【v2.6.14 P0】第一轮走冷启动闸门（3 路），之后回到稳态并发（8 路）。
            var isColdStart = Volatile.Read(ref this.testRound) == 0;
            Interlocked.Increment(ref this.testRound);

            var tasks = this.dnsEndPointAddress
                .OrderBy(item => item.Value.Length)
                .Select(keyValue => this.TestSpeedOneAsync(keyValue.Key, keyValue.Value, hostsOnly, isColdStart, cancellationToken,
                    () => Interlocked.Increment(ref domainCount),
                    addr => Interlocked.Add(ref addressCount, addr)))
                .ToArray();

            await Task.WhenAll(tasks);

            // 【v2.6.14 P0】把本轮结果落盘，供下次启动直接装载。
            await this.SaveStateAsync(cancellationToken);
            return (domainCount, addressCount);
        }

        /// <summary>
        /// 【v2.6.14 P0】把当前候选池落盘。
        /// <para>
        /// 只写"有候选IP"的域名；节流 30 秒，避免失败重选时反复写盘。
        /// 写失败只记日志（PersistenceService 内部已吞异常），不影响解析主链路。
        /// </para>
        /// </summary>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        private async Task SaveStateAsync(CancellationToken cancellationToken, bool force = false)
        {
            if (force == false && DateTime.UtcNow - this.lastSavedUtc < minSaveInterval)
            {
                return;
            }
            if (Interlocked.Exchange(ref this.stateDirty, 0) == 0)
            {
                return;
            }
            this.lastSavedUtc = DateTime.UtcNow;

            try
            {
                // 【v2.6.15 P0-2】只落盘"已完成探测"的地址。
                // 旧实现把探测不出耗时的地址写成 elapsedMilliseconds=0，
                // 而 IPAddressService.Seed 又把 <=0 转成 1ms（比所有真实 RTT 都小），
                // 于是未验证 IP 在重启后被当作最优排到队首（实测 26/180 个）。
                // 零值必须显式定义语义：这里直接排除，落盘文件里不再出现 elapsed=0。
                var items = this.dnsEndPointAddress
                    .Select(item => new PersistedEndPoint(
                        item.Key,
                        item.Value
                            .Select(address => this.addressService.TryGetElapsed(item.Key, address, out var elapsed)
                                ? new PersistedAddress(address, elapsed)
                                : null)
                            .Where(addr => addr != null)
                            .Select(addr => addr!)
                            .ToArray()))
                    .Where(item => item.Addresses.Count > 0)
                    .ToArray();

                await this.persistence.WriteEndPointsAsync(items, cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
        }

        /// <summary>
        /// 对单个域名做解析测速，并记录结果
        /// </summary>
        /// <param name="onDomainTested">该域名参与测速后回调（并发计数用）</param>
        /// <param name="onAddressCount">回报该域名测速后的可用IP数（并发计数用）</param>
        /// <param name="isColdStart">是否为启动首轮（走更保守的并发闸门）</param>
        private async Task TestSpeedOneAsync(
            DnsEndPoint dnsEndPoint,
            IPAddress[] oldAddresses,
            bool hostsOnly,
            bool isColdStart,
            CancellationToken cancellationToken,
            Func<int> onDomainTested,
            Action<int> onAddressCount)
        {
            var gate = isColdStart ? this.coldStartSemaphore : this.speedSemaphore;
            try
            {
                await gate.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                var probed = await this.addressService.GetAddressesAsync(dnsEndPoint, oldAddresses, hostsOnly, cancellationToken);

                // 【v2.6.13 A2】合并而非覆盖：本次探测只选出 1 个 IP 时（网络抖动常见），
                // 旧候选仍保留在后作为兜底，避免"刷新后候选池塌缩为单点、随后该点被阻断
                // 就整个域名不可用"。新结果优先，健康度排序会把好 IP 排前。
                var newAddresses = MergeAddresses(probed, oldAddresses);
                this.dnsEndPointAddress[dnsEndPoint] = newAddresses;
                Volatile.Write(ref this.stateDirty, 1);
                onAddressCount(newAddresses.Length);
                onDomainTested();

                // 【v2.6.15 P1-1】比较前 3 个即可决定是否记日志（前 N 变化必有变化），
                // 但**打印必须打完整池**——旧实现 Take(3) 后打印，
                // 让人误以为候选池恒为 3 个，实际持久化文件里是 4~8 个。
                var oldSegmentums = oldAddresses.Take(MAX_IP_COUNT);
                var newSegmentums = newAddresses.Take(MAX_IP_COUNT);
                if (oldSegmentums.SequenceEqual(newSegmentums) == false)
                {
                    // 【v2.6.15 P1-1】打印完整候选池：Take(3) 只用于判断变化，
                    // 打印若仍截断会掩盖真实池大小（真实为 4~8 个）。
                    var addressArray = string.Join(", ", newAddresses.Select(item => item.ToString()));
                    this.logger.LogInformation($"{dnsEndPoint.Host}:{dnsEndPoint.Port}->[{addressArray}]");
                }
            }
            catch (OperationCanceledException)
            {
                // 停机取消属正常路径，静默处理
            }
            catch (Exception ex)
            {
                // 单个域名失败不能影响其余域名（串行版本下一个卡住就全线停摆）
                this.logger.LogWarning($"{dnsEndPoint.Host}:{dnsEndPoint.Port} 解析测速失败：{ex.Message}");
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>
        /// 刷新所有域名的IP（清空缓存并重新解析测速）
        /// </summary>
        /// <param name="cancellationToken"></param>
        /// <returns>刷新结果</returns>
        public async Task<RefreshIpResult> RefreshAsync(CancellationToken cancellationToken = default)
        {
            this.logger.LogInformation("触发IP刷新：重新解析测速（保留探测缓存，避免失败时全量重探）");

            // 主动解除所有域名的IP拉黑状态。
            // 拉黑本身只在 BlacklistDuration 内自然过期，若不在刷新时清除，
            // 一次网络瞬断导致的集体拉黑会让该域名在拉黑期内完全不可用；
            // 而单域名冷却只有30秒，远短于2分钟拉黑时长，两者不配合就没有恢复路径。
            foreach (var endPoint in this.dnsEndPointAddress.Keys)
            {
                this.healthTracker.Reset(endPoint.Host);
            }

            // 【关键】失败恢复路径下刻意不清探测缓存（addressElapsedCache）。
            // 该缓存有 5 分钟有效期，清掉它会让下一轮测速对每个候选 IP 重新发起一次连接，
            // 而本方法正是由"连接失败"触发的——于是形成正反馈：
            //   连不上 → 清探测缓存 → 全量重探（数十次并发建连）→ 更像攻击流量 → 更容易被阻断 → 连不上
            // 保留缓存让重探只发生在真正过期时，故障恢复的额外建连量被压到最低。
            // 手动刷新（RefreshHostsAsync）语义不同，仍走完整清缓存。
            //
            // 但**解析结果必须失效**：DoH 正缓存有 10 分钟，若不清，重解析会原样拿回
            // 同一批刚被阻断的 IP，"恢复"只是把坏 IP 再排一遍，恢复速度永远快不起来。
            // 这里只清 DNS/DoH 的解析结果（换IP 的来源），不动探测缓存（避免探测风暴）。
            this.dnsClient.InvalidateCache();

            var (domainCount, addressCount) = await this.TestSpeedAsync(hostsOnly: false, cancellationToken);
            var hosts = await this.hostsService.RefreshAsync(cancellationToken);
            return new RefreshIpResult
            {
                DomainCount = domainCount,
                AddressCount = addressCount,
                HostsUpdated = hosts.Success,
                HostsDomainCount = hosts.DomainCount,
                HostsError = hosts.Error,
                HostsSource = hosts.Source,
            };
        }

        /// <summary>
        /// 【v2.6.15 P0-3】只刷新单个域名的IP：单域名故障触发全量刷新属于自我放大。
        /// <para>
        /// 旧链路：HttpClientHandler 连不上 → RefreshAsync() → 对全部 25 个域名
        /// 重解析+测速+拉 hosts。12-25 日志实测两秒内被触发多次，故障时反而制造
        /// 数十次并发建连（探测风暴），进一步恶化连通性。
        /// 本方法把恢复作用域收敛到故障域名：清它的解析缓存、重置健康度、
        /// 重新解析测速并落盘；其余域名零影响。
        /// 全量刷新仍保留给 /refresh-ip 手动入口（RefreshAsync/RefreshHostsAsync）。
        /// </para>
        /// </summary>
        /// <param name="host">故障域名</param>
        /// <param name="cancellationToken"></param>
        /// <returns>是否完成了刷新</returns>
        public async Task<bool> RefreshHostAsync(string host, CancellationToken cancellationToken = default)
        {
            var endPoint = new DnsEndPoint(host, 443);
            if (this.dnsEndPointAddress.ContainsKey(endPoint) == false)
            {
                // 未纳入管理的域名（不在 appsettings 域名表里），无可刷新状态
                return false;
            }

            this.logger.LogInformation($"触发 {host} 单域名IP刷新");

            // 与全量刷新同语义，但只作用于该域名：
            // 1) 解除该域名的IP拉黑（拉黑期内没有恢复路径）；
            // 2) 清该域名的 DNS/DoH 解析缓存（否则重解析原样拿回同一批坏IP）；
            // 3) 重新解析测速（复用探测缓存，不产生全量重探）。
            this.healthTracker.Reset(host);
            this.dnsClient.InvalidateHost(host, endPoint.Port);

            var oldAddresses = this.dnsEndPointAddress[endPoint];
            await this.TestSpeedOneAsync(
                endPoint,
                oldAddresses,
                hostsOnly: false,
                isColdStart: false,
                cancellationToken,
                onDomainTested: () => 0,
                onAddressCount: _ => { });

            // 刷新结果立即落盘（绕过 30s 节流：恢复动作的结果值得马上持久化）
            await this.SaveStateAsync(cancellationToken, force: true);
            return true;
        }

        /// <summary>
        /// 上报一次连接成功
        /// </summary>
        /// <param name="endPoint">节点</param>
        /// <param name="address">IP</param>
        public void ReportSuccess(DnsEndPoint endPoint, IPAddress address)
        {
            this.healthTracker.ReportSuccess(endPoint.Host, address);

            // 【v2.6.13 A4】成功 IP 记忆：把刚连上的 IP 提到候选首位，
            // 后续并发请求直接命中，不再逐个试错（上游 v2.4.4 修「页面转圈」的机制）。
            if (this.dnsEndPointAddress.TryGetValue(endPoint, out var addresses) &&
                addresses.Length > 1 &&
                addresses[0].Equals(address) == false)
            {
                var reordered = ReorderWithFirst(addresses, address);
                if (ReferenceEquals(reordered, addresses) == false)
                {
                    this.dnsEndPointAddress[endPoint] = reordered;
                    Volatile.Write(ref this.stateDirty, 1);
                }
            }
        }

        /// <summary>
        /// 上报一次连接失败
        /// </summary>
        /// <param name="endPoint">节点</param>
        /// <param name="address">IP</param>
        public void ReportFailure(DnsEndPoint endPoint, IPAddress address)
        {
            this.healthTracker.ReportFailure(endPoint.Host, address);

            // 首选IP 已被拉黑时立即重选，避免后续请求继续排队等它的超时。
            // 每个域名REFRESH_COOLDOWN（10s）内最多触发一次，防止失败风暴把 DNS 打满。
            var blacklisted = this.healthTracker.IsBlacklisted(endPoint.Host, address);
            if (blacklisted == false)
            {
                return;
            }

            if (this.dnsEndPointAddress.TryGetValue(endPoint, out var addresses) == false ||
                addresses.Length == 0)
            {
                return;
            }

            // 【恢复速度】只有"首选IP 被拉黑"这一种情况会刷新，条件过窄：
            // 若首选 IP 仍可用（尚未累计到阈值）而次选已连续失败拉黑，
            // 该域名实际上已只剩一个候选IP 且它是坏的，此时不会触发刷新，
            // 只能等 10分钟 DoH 缓存自然过期才可能换IP。
            // 放宽为：只要被拉黑的IP 仍占据候选列表前部（有新IP 可顶替）就触发重选。
            var topCount = Math.Min(MAX_IP_COUNT, addresses.Length);
            var occupiesTop = false;
            for (var i = 0; i < topCount; i++)
            {
                if (addresses[i].Equals(address))
                {
                    occupiesTop = true;
                    break;
                }
            }

            if (occupiesTop == false)
            {
                return;
            }

            var now = DateTime.UtcNow;
            if (this.refreshCooldown.TryGetValue(endPoint.Host, out var last) && now - last < REFRESH_COOLDOWN)
            {
                return;
            }
            this.refreshCooldown[endPoint.Host] = now;

            this.logger.LogInformation(
                $"{endPoint.Host} 的 {address} 已被判定不可用，立即触发IP更新以尽快恢复");

            // 观察异常：否则刷新失败会成为 unobserved task exception 而完全静默
            _ = this.RefreshAsync().ContinueWith(
                task => this.logger.LogError(task.Exception ?? new Exception("未知异常"), $"{endPoint.Host} 自动刷新IP失败"),
                TaskContinuationOptions.OnlyOnFaulted);
        }

        /// <summary>
        /// 该IP是否已被判定为不可用
        /// </summary>
        /// <param name="endPoint">节点</param>
        /// <param name="address">IP</param>
        /// <returns></returns>
        public bool IsBlacklisted(DnsEndPoint endPoint, IPAddress address)
        {
            return this.healthTracker.IsBlacklisted(endPoint.Host, address);
        }

        /// <summary>
        /// 刷新所有域名的IP（仅使用在线hosts源，不发起DNS查询）
        /// </summary>
        /// <param name="cancellationToken"></param>
        /// <returns>刷新结果</returns>
        public async Task<RefreshIpResult> RefreshHostsAsync(CancellationToken cancellationToken = default)
        {
            this.logger.LogInformation("手动触发IP刷新：仅使用在线hosts源");
            this.addressService.ClearCache();

            // 【v2.6.6 P1-2】force=true：用户显式点击"刷新"，必须真的去拉一次源，
            // 不能被后台 5 分钟节流挡成"点了没反应"。
            var hosts = await this.hostsService.RefreshAsync(cancellationToken, force: true);
            var (domainCount, addressCount) = await this.TestSpeedAsync(hostsOnly: true, cancellationToken);
            return new RefreshIpResult
            {
                DomainCount = domainCount,
                AddressCount = addressCount,
                HostsUpdated = hosts.Success,
                HostsDomainCount = hosts.DomainCount,
                HostsError = hosts.Error,
                HostsSource = hosts.Source,
            };
        }

        /// <summary>
        /// 获取IP健康度快照
        /// </summary>
        /// <param name="includeHealthy">是否包含健康条目</param>
        /// <param name="maxCount">最大条数</param>
        /// <returns></returns>
        public IReadOnlyList<IpHealthSnapshot> GetIpHealth(bool includeHealthy = true, int maxCount = 200)
        {
            return this.healthTracker.GetSnapshots(includeHealthy, maxCount);
        }
    }
}
