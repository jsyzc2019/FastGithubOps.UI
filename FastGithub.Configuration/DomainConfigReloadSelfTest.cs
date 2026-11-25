using Microsoft.Extensions.Options;
using System;
using System.Linq;

namespace FastGithub.Configuration
{
    /// <summary>
    /// 域名配置热重载自检。
    /// </summary>
    public static class DomainConfigReloadSelfTest
    {
        public static int Run()
        {
            var failed = Verify("匹配精确规则后热重载，进行中的查找保留旧配置", VerifyInFlightLookup());
            return failed + Verify("配置值变更和新增规则后，查询使用新版缓存", VerifyCacheInvalidation());
        }

        private static bool VerifyInFlightLookup()
        {
            const string domain = "api.example.test";
            const string wildcard = "*.example.test";
            var exact = new DomainConfig { TlsSni = true };
            var fallback = new DomainConfig();
            var options = new ReloadableOptionsMonitor(new FastGithubOptions
            {
                DomainConfigs = { [wildcard] = fallback, [domain] = exact }
            });
            var config = new FastGithubConfig(options);

            var oldSnapshot = config.CaptureDomainConfigSnapshot();
            var oldMatch = oldSnapshot.MatchRule(domain);

            // 控制发布发生在旧规则匹配之后、使用匹配结果之前。
            options.Reload(new FastGithubOptions
            {
                DomainConfigs = { [wildcard] = fallback }
            });

            return ReferenceEquals(oldMatch?.Value, exact) &&
                ReferenceEquals(oldSnapshot.Resolve(domain), exact) &&
                config.TryGetDomainConfig(domain, out var current) &&
                ReferenceEquals(current, fallback) &&
                config.GetDomainPatterns().Select(pattern => pattern.ToString()).SequenceEqual(new[] { wildcard });
        }

        private static bool VerifyCacheInvalidation()
        {
            const string changedDomain = "api.example.test";
            const string addedDomain = "new.example.test";
            const string removedDomain = "stale.example.test";
            var initial = new DomainConfig();
            var updated = new DomainConfig { TlsSni = true };
            var options = new ReloadableOptionsMonitor(new FastGithubOptions
            {
                DomainConfigs = { [changedDomain] = initial, [removedDomain] = initial }
            });
            var config = new FastGithubConfig(options);
            if (config.TryGetDomainConfig(changedDomain, out var previous) == false ||
                ReferenceEquals(previous, initial) == false ||
                config.IsMatch(addedDomain) ||
                config.IsMatch(removedDomain) == false)
            {
                return false;
            }

            options.Reload(new FastGithubOptions
            {
                DomainConfigs = { [changedDomain] = updated, [addedDomain] = updated }
            });

            return config.TryGetDomainConfig(changedDomain, out var changed) &&
                ReferenceEquals(changed, updated) &&
                config.TryGetDomainConfig(addedDomain, out var added) &&
                ReferenceEquals(added, updated) &&
                config.IsMatch(removedDomain) == false;
        }

        private static int Verify(string name, bool passed)
        {
            Console.WriteLine(passed ? $"  OK   {name}" : $"  FAIL {name}");
            return passed ? 0 : 1;
        }

        private sealed class ReloadableOptionsMonitor(FastGithubOptions initial) : IOptionsMonitor<FastGithubOptions>
        {
            private Action<FastGithubOptions, string?>? onChange;

            public FastGithubOptions CurrentValue { get; private set; } = initial;

            public FastGithubOptions Get(string? name) => this.CurrentValue;

            public IDisposable? OnChange(Action<FastGithubOptions, string?> listener)
            {
                this.onChange += listener;
                return null;
            }

            public void Reload(FastGithubOptions updated)
            {
                this.CurrentValue = updated;
                this.onChange?.Invoke(updated, null);
            }
        }
    }
}
