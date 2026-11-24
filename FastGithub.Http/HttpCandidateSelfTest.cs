using FastGithub.Configuration;
using FastGithub.DomainResolve;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace FastGithub.Http
{
    /// <summary>
    /// 用模拟拨号和解析验证固定 IP 优先、动态回退及自动选路。
    /// </summary>
    public static class HttpCandidateSelfTest
    {
        public static int Run()
        {
            var fixedAddresses = new[]
            {
                IPAddress.Parse("192.0.2.10"),
                IPAddress.Parse("192.0.2.11"),
                IPAddress.Parse("192.0.2.12")
            };
            var dynamicAddress = IPAddress.Parse("192.0.2.20");

            var failed = VerifyConnection("固定 IP 成功时直接返回并记录固定来源",
                new DomainConfig { IPAddress = fixedAddresses[0] }, fixedAddresses[0], new[] { dynamicAddress }, null,
                GitHubConnectionSource.Fixed,
                $"拨号 {fixedAddresses[0]}");
            failed += VerifyConnection("三个固定 IP 均失败时尝试去重后的动态地址",
                new DomainConfig { IPAddresses = fixedAddresses }, dynamicAddress, new[] { fixedAddresses[0], dynamicAddress },
                null, GitHubConnectionSource.DynamicFallback,
                $"拨号 {fixedAddresses[0]}", $"拨号 {fixedAddresses[1]}", $"拨号 {fixedAddresses[2]}", "动态解析", $"拨号 {dynamicAddress}");
            failed += VerifyConnection("固定地址被跳过时仍显示动态回退",
                new DomainConfig { IPAddresses = fixedAddresses }, dynamicAddress, new[] { dynamicAddress },
                fixedAddresses, GitHubConnectionSource.DynamicFallback, "动态解析", $"拨号 {dynamicAddress}");
            failed += VerifyConnection("自动选路首选快速成功时只拨号一次",
                new DomainConfig(), dynamicAddress, new[] { dynamicAddress, fixedAddresses[0] }, null,
                GitHubConnectionSource.Dynamic, "动态解析", $"拨号 {dynamicAddress}");
            failed += VerifyStaggeredConnection(dynamicAddress, fixedAddresses[0]);
            failed += VerifySlowBackup(dynamicAddress, fixedAddresses[0]);
            failed += VerifyCallerCancellation(dynamicAddress, fixedAddresses[0]);
            failed += VerifyThirdCandidate(dynamicAddress, fixedAddresses[0], fixedAddresses[1]);
            return failed;
        }

        private static int VerifyConnection(string name, DomainConfig config, IPAddress reachable,
            IPAddress[] resolved, IPAddress[]? blacklisted, GitHubConnectionSource source, params string[] expected)
        {
            var steps = new List<string>();
            var status = new GitHubConnectionStatus();
            using var handler = new HttpClientHandler(config, new ResolverStub(steps, resolved, blacklisted), null, status);
            try
            {
                using var stream = handler.ConnectWithCandidatesAsync(new DnsEndPoint("github.com", 443), Connect, CancellationToken.None)
                    .GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  FAIL {name}（{ex.Message}）");
                return 1;
            }

            var latest = status.Latest;
            var passed = steps.SequenceEqual(expected) && latest != null && latest.Address.Equals(reachable) && latest.Source == source;
            Console.WriteLine(passed ? $"  OK   {name}" : $"  FAIL {name}（实际顺序 {string.Join("、", steps)}，记录 {latest}）");
            return passed ? 0 : 1;

            ValueTask<(Stream Stream, bool FullyVerified)> Connect(IPEndPoint endPoint, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                steps.Add($"拨号 {endPoint.Address}");
                return endPoint.Address.Equals(reachable)
                    ? ValueTask.FromResult<(Stream, bool)>((Stream.Null, true))
                    : ValueTask.FromException<(Stream, bool)>(new IOException("模拟连接失败"));
            }
        }

        private static int VerifyStaggeredConnection(IPAddress slowAddress, IPAddress backupAddress)
        {
            const string name = "胜出连接立即返回，迟到连接取消并释放";
            var resolver = new ResolverStub(new List<string>(), new[] { slowAddress, backupAddress }, null);
            var status = new GitHubConnectionStatus();
            using var handler = new HttpClientHandler(new DomainConfig(), resolver, null, status);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var loserStream = new TrackedStream();
            var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseLoser = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var backupStartedBeforeCancellation = false;

            try
            {
                var connection = handler.ConnectWithCandidatesAsync(new DnsEndPoint("github.com", 443), Connect, deadline.Token);
                using var stream = connection.AsTask().WaitAsync(deadline.Token).GetAwaiter().GetResult();
                var loserStillPending = loserStream.Disposed.Task.IsCompleted == false;
                canceled.Task.WaitAsync(deadline.Token).GetAwaiter().GetResult();
                releaseLoser.SetResult();
                loserStream.Disposed.Task.WaitAsync(deadline.Token).GetAwaiter().GetResult();

                var passed = ReferenceEquals(stream, Stream.Null) && backupStartedBeforeCancellation &&
                    loserStillPending && resolver.Failures.Count == 0 &&
                    resolver.Successes.SequenceEqual(new[] { backupAddress }) &&
                    status.Latest?.Address.Equals(backupAddress) == true;
                Console.WriteLine(passed ? $"  OK   {name}" : $"  FAIL {name}");
                return passed ? 0 : 1;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  FAIL {name}（{ex.Message}）");
                return 1;
            }
            finally
            {
                releaseLoser.TrySetResult();
            }

            async ValueTask<(Stream Stream, bool FullyVerified)> Connect(IPEndPoint endPoint, CancellationToken token)
            {
                if (endPoint.Address.Equals(slowAddress))
                {
                    using var registration = token.Register(() => canceled.TrySetResult());
                    // 模拟收到取消后仍需等待的 TLS 握手。
                    await releaseLoser.Task;
                    return (loserStream, true);
                }

                backupStartedBeforeCancellation = canceled.Task.IsCompleted == false;
                return (Stream.Null, true);
            }
        }

        private static int VerifySlowBackup(IPAddress first, IPAddress backup)
        {
            const string name = "慢备用在剩余总预算内完成建连";
            var resolver = new ResolverStub(new List<string>(), new[] { first, backup }, null);
            using var handler = new HttpClientHandler(new DomainConfig(), resolver);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var backupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            try
            {
                using var stream = handler.ConnectWithCandidatesAsync(new DnsEndPoint("github.com", 443), Connect, deadline.Token)
                    .AsTask().WaitAsync(deadline.Token).GetAwaiter().GetResult();
                var passed = ReferenceEquals(stream, Stream.Null) &&
                    resolver.Failures.SequenceEqual(new[] { first }) &&
                    resolver.Successes.SequenceEqual(new[] { backup });
                Console.WriteLine(passed ? $"  OK   {name}" : $"  FAIL {name}");
                return passed ? 0 : 1;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  FAIL {name}（{ex.Message}）");
                return 1;
            }

            async ValueTask<(Stream Stream, bool FullyVerified)> Connect(IPEndPoint endPoint, CancellationToken token)
            {
                if (endPoint.Address.Equals(first))
                {
                    await backupStarted.Task.WaitAsync(token);
                    throw new IOException("模拟首选连接失败");
                }

                backupStarted.SetResult();
                // 首选的初始时间片至多 5 秒，备用可使用仍剩余的约 9 秒。
                await Task.Delay(TimeSpan.FromSeconds(6), token);
                return (Stream.Null, true);
            }
        }

        private static int VerifyCallerCancellation(IPAddress first, IPAddress backup)
        {
            const string name = "请求取消时不记录候选失败";
            var resolver = new ResolverStub(new List<string>(), new[] { first, backup }, null);
            using var handler = new HttpClientHandler(new DomainConfig(), resolver);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var request = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var backupStarted = false;

            try
            {
                using var stream = handler.ConnectWithCandidatesAsync(new DnsEndPoint("github.com", 443), Connect, request.Token)
                    .AsTask().WaitAsync(deadline.Token).GetAwaiter().GetResult();
                Console.WriteLine($"  FAIL {name}（请求仍然完成）");
                return 1;
            }
            catch (OperationCanceledException)
            {
                var passed = backupStarted && deadline.IsCancellationRequested == false &&
                    resolver.Failures.Count == 0 && resolver.Successes.Count == 0;
                Console.WriteLine(passed ? $"  OK   {name}" : $"  FAIL {name}");
                return passed ? 0 : 1;
            }

            async ValueTask<(Stream Stream, bool FullyVerified)> Connect(IPEndPoint endPoint, CancellationToken token)
            {
                if (endPoint.Address.Equals(backup))
                {
                    backupStarted = true;
                    request.Cancel();
                }

                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return (Stream.Null, true);
            }
        }

        private sealed class TrackedStream : MemoryStream
        {
            public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            protected override void Dispose(bool disposing)
            {
                base.Dispose(disposing);
                if (disposing)
                {
                    this.Disposed.TrySetResult();
                }
            }
        }

        private static int VerifyThirdCandidate(IPAddress first, IPAddress backup, IPAddress third)
        {
            const string name = "并行尝试均失败后继续尝试第三个地址";
            var resolver = new ResolverStub(new List<string>(), new[] { first, backup, third }, null);
            using var handler = new HttpClientHandler(new DomainConfig(), resolver);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(7));
            var backupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            try
            {
                using var stream = handler.ConnectWithCandidatesAsync(new DnsEndPoint("github.com", 443), Connect, deadline.Token)
                    .GetAwaiter().GetResult();
                var passed = resolver.Successes.SequenceEqual(new[] { third }) &&
                    resolver.Failures.Count == 2 && resolver.Failures.Contains(first) && resolver.Failures.Contains(backup);
                Console.WriteLine(passed ? $"  OK   {name}" : $"  FAIL {name}");
                return passed ? 0 : 1;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  FAIL {name}（{ex.Message}）");
                return 1;
            }

            async ValueTask<(Stream Stream, bool FullyVerified)> Connect(IPEndPoint endPoint, CancellationToken token)
            {
                if (endPoint.Address.Equals(third))
                {
                    return (Stream.Null, true);
                }

                if (endPoint.Address.Equals(backup))
                {
                    backupStarted.SetResult();
                }

                await backupStarted.Task.WaitAsync(token);
                throw new IOException("模拟连接失败");
            }
        }

        private sealed class ResolverStub(List<string> steps, IPAddress[] resolved, IPAddress[]? blacklisted) : IDomainResolver
        {
            public List<IPAddress> Successes { get; } = new();
            public List<IPAddress> Failures { get; } = new();

            public async IAsyncEnumerable<IPAddress> ResolveAsync(
                DnsEndPoint endPoint, [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                steps.Add("动态解析");
                await Task.Yield();
                foreach (var address in resolved)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return address;
                }
            }

            public bool IsBlacklisted(DnsEndPoint endPoint, IPAddress address) => blacklisted?.Contains(address) == true;

            public void ReportSuccess(DnsEndPoint endPoint, IPAddress address) => this.Successes.Add(address);

            public void ReportFailure(DnsEndPoint endPoint, IPAddress address) => this.Failures.Add(address);

            public Task TestSpeedAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task<RefreshIpResult> RefreshAsync(CancellationToken cancellationToken = default) => Task.FromResult(new RefreshIpResult());

            public Task<RefreshIpResult> RefreshHostsAsync(CancellationToken cancellationToken = default) => this.RefreshAsync(cancellationToken);

            public IReadOnlyList<IpHealthSnapshot> GetIpHealth(bool includeHealthy = true, int maxCount = 200) => Array.Empty<IpHealthSnapshot>();
        }
    }
}
