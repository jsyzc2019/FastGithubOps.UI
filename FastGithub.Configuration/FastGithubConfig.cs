using Microsoft.Extensions.Options;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Threading;

namespace FastGithub.Configuration
{
    /// <summary>
    /// FastGithub配置
    /// </summary>
    public class FastGithubConfig
    {
        private DomainConfigSnapshot domainConfigSnapshot;

        /// <summary>
        /// http代理端口
        /// </summary>
        public int HttpProxyPort { get; set; }

        /// <summary>
        /// 回退的dns
        /// </summary>
        public IPEndPoint[] FallbackDns { get; set; }

        /// <summary>
        /// FastGithub配置
        /// </summary>
        /// <param name="options"></param>
        public FastGithubConfig(IOptionsMonitor<FastGithubOptions> options)
        {
            var opt = options.CurrentValue;

            this.HttpProxyPort = opt.HttpProxyPort;
            this.FallbackDns = opt.FallbackDns;
            this.domainConfigSnapshot = new DomainConfigSnapshot(opt.DomainConfigs);

            options.OnChange(opt => this.Update(opt));
        }

        /// <summary>
        /// 更新配置
        /// </summary>
        /// <param name="options"></param>
        private void Update(FastGithubOptions options)
        {
            this.HttpProxyPort = options.HttpProxyPort;
            this.FallbackDns = options.FallbackDns;

            // 规则表及其命中和未命中缓存一起发布。已经开始的查找可以继续使用旧快照。
            Volatile.Write(ref this.domainConfigSnapshot, new DomainConfigSnapshot(options.DomainConfigs));
        }

        internal DomainConfigSnapshot CaptureDomainConfigSnapshot()
        {
            return Volatile.Read(ref this.domainConfigSnapshot);
        }

        /// <summary>
        /// 是否匹配指定的域名
        /// </summary>
        /// <param name="domain"></param>
        /// <returns></returns>
        public bool IsMatch(string domain)
        {
            return this.TryGetDomainConfig(domain, out _);
        }

        /// <summary>
        /// 尝试获取域名配置
        /// </summary>
        /// <param name="domain"></param>
        /// <param name="value"></param>
        /// <returns></returns>
        public bool TryGetDomainConfig(string domain, [MaybeNullWhen(false)] out DomainConfig value)
        {
            var snapshot = this.CaptureDomainConfigSnapshot();
            value = snapshot.Resolve(domain);
            return value != null;
        }

        /// <summary>
        /// 获取所有域名表达式
        /// </summary>
        /// <returns></returns>
        public DomainPattern[] GetDomainPatterns()
        {
            return this.CaptureDomainConfigSnapshot().GetDomainPatterns();
        }

        internal sealed class DomainConfigSnapshot
        {
            private readonly SortedDictionary<DomainPattern, DomainConfig> rules = new();
            private readonly ConcurrentDictionary<string, DomainConfig?> cache = new();

            internal DomainConfigSnapshot(Dictionary<string, DomainConfig> configs)
            {
                foreach (var (pattern, config) in configs)
                {
                    this.rules.Add(new DomainPattern(pattern), config);
                }
            }

            internal DomainConfig? Resolve(string domain)
            {
                return this.cache.GetOrAdd(domain, static (name, snapshot) => snapshot.MatchRule(name)?.Value, this);
            }

            internal KeyValuePair<DomainPattern, DomainConfig>? MatchRule(string domain)
            {
                foreach (var rule in this.rules)
                {
                    if (rule.Key.IsMatch(domain))
                    {
                        return rule;
                    }
                }

                return null;
            }

            internal DomainPattern[] GetDomainPatterns()
            {
                return this.rules.Keys.ToArray();
            }
        }
    }
}
