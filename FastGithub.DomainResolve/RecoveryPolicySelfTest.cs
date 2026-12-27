using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace FastGithub.DomainResolve
{
    /// <summary>
    /// 【v2.6.15 P0】恢复策略自检。
    /// <para>
    /// 覆盖三个 P0 的可独立断言点：
    /// 1) P0-1 令牌贯通：RequestContext 必须携带请求级令牌，DohResolver.ResolveAsync
    ///    的等待方超时必须真的能在预算内返回（历史上解析阶段是 25s 预算的盲区，
    ///    实测失败请求跑到 34.5~35.6s = 25s 解析空转 + 10s 建连）；
    /// 2) P0-2 零值语义：elapsed=0 是"从未探测成功"，绝不能被当作最优耗时（1ms）参与排序；
    /// 3) P0-3 作用域收敛：InvalidateHost 只影响指定域名的 DoH 缓存，
    ///    RefreshHostAsync 必须存在于 IDomainResolver（接口演进防回归）。
    /// </para>
    /// </summary>
    public static class RecoveryPolicySelfTest
    {
        private static int failed;

        public static int Run()
        {
            TestZeroElapsedSemantics();
            TestDohInvalidateHostScope();
            TestDohWaiterTimeout();
            TestRefreshHostAsyncOnInterface();

            Console.WriteLine(failed == 0
                ? "RecoveryPolicySelfTest: 全部通过"
                : $"RecoveryPolicySelfTest: 失败 {failed} 项");
            return failed;
        }

        private static void Assert(bool condition, string message)
        {
            if (condition)
            {
                Console.WriteLine($"  OK   {message}");
            }
            else
            {
                failed++;
                Console.WriteLine($"  FAIL {message}");
            }
        }

        /// <summary>
        /// P0-2：零值 = 未验证。排序/落盘/装载三处都必须拒绝 <=0 的耗时。
        /// </summary>
        private static void TestZeroElapsedSemantics()
        {
            Console.WriteLine("P0-2 零值语义（未验证 IP 不再伪装成最优）");
            Assert(IPAddressService.IsVerifiedElapsed(TimeSpan.Zero) == false, "elapsed=0 判为未验证");
            Assert(IPAddressService.IsVerifiedElapsed(TimeSpan.FromMilliseconds(-1d)) == false, "elapsed<0 判为未验证");
            Assert(IPAddressService.IsVerifiedElapsed(TimeSpan.FromMilliseconds(1d)), "elapsed=1ms 判为已验证");
            Assert(IPAddressService.IsVerifiedElapsed(TimeSpan.FromMilliseconds(500d)), "elapsed=500ms 判为已验证");
        }

        /// <summary>
        /// P0-3：InvalidateHost 只清指定域名的正/负缓存，其余域名不受影响。
        /// </summary>
        private static void TestDohInvalidateHostScope()
        {
            Console.WriteLine("P0-3 单域名缓存失效作用域");
            var resolver = CreateDohResolver();
            var host = "selftest-invalidhost.example.invalid";

            // 直接往正缓存里写两条（通过反射访问私有字典），失效一条、留一条
            var positiveCacheField = typeof(DohResolver).GetField("positiveCache",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            Assert(positiveCacheField != null, "positiveCache 字段可反射访问");
            if (positiveCacheField == null)
            {
                return;
            }
            var positiveCache = (System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime, IReadOnlyList<IPAddress>)>)
                positiveCacheField.GetValue(resolver)!;
            var a = IPAddress.Parse("140.82.121.4");
            var b = IPAddress.Parse("140.82.121.5");
            positiveCache[host] = (DateTime.UtcNow.AddMinutes(1d), new[] { a });
            positiveCache["other.example.invalid"] = (DateTime.UtcNow.AddMinutes(1d), new[] { b });

            resolver.InvalidateHost(host);

            Assert(positiveCache.ContainsKey(host) == false, "指定域名的正缓存已清除");
            Assert(positiveCache.ContainsKey("other.example.invalid"), "其他域名的正缓存不受影响");
        }

        /// <summary>
        /// P0-1：合流任务不响应等待方令牌时，等待方自己的预算必须生效并抛出取消；
        /// 同时，等待方取消不得把仍在运行的合流任务从 inflight 里删掉。
        /// </summary>
        private static void TestDohWaiterTimeout()
        {
            Console.WriteLine("P0-1 等待方预算独立生效 + 合流任务不被等待方误删");
            var resolver = CreateDohResolver();
            var host = "selftest-hang.example.invalid";

            var inflightField = typeof(DohResolver).GetField("inflight",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            Assert(inflightField != null, "inflight 字段可反射访问");
            if (inflightField == null)
            {
                return;
            }
            var inflight = (System.Collections.Concurrent.ConcurrentDictionary<string,
                Lazy<Task<IReadOnlyList<IPAddress>>>>)
                inflightField.GetValue(resolver)!;

            // 500ms 后完成，足够让等待方 100ms 预算先到期
            var shared = new Lazy<Task<IReadOnlyList<IPAddress>>>(() => Task.Run(async () =>
            {
                await Task.Delay(500);
                return (IReadOnlyList<IPAddress>)Array.Empty<IPAddress>();
            }, CancellationToken.None));
            inflight[host] = shared;
            // 注册与生产代码相同的完成回调，确保清理逻辑也被覆盖
            resolver.TrackInflightTask(host, shared);

            using var cts = new CancellationTokenSource(100);
            var stopwatch = Stopwatch.StartNew();
            var canceled = false;
            try
            {
                resolver.ResolveAsync(host, cts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                canceled = true;
            }
            stopwatch.Stop();

            Assert(canceled, "等待方预算到期抛出 OperationCanceledException（由请求链路映射为 504）");
            Assert(stopwatch.Elapsed < TimeSpan.FromSeconds(2d),
                $"等待方及时返回（实际 {stopwatch.Elapsed.TotalMilliseconds:F0}ms）");
            Assert(inflight.ContainsKey(host), "等待方取消后，仍在运行的合流任务仍保留在 inflight 中");

            // 等合流任务结束，完成回调应负责清理（等待方早已离开）。
            // ContinueWith 与 GetResult 的唤醒顺序无保证，自旋等一小段上限避免测试抖动。
            shared.Value.GetAwaiter().GetResult();
            var cleaned = SpinWait.SpinUntil(() => inflight.ContainsKey(host) == false, TimeSpan.FromSeconds(2d));
            Assert(cleaned, "合流任务完成后由完成回调清理 inflight");
        }

        /// <summary>
        /// P0-3：接口必须声明 RefreshHostAsync（HttpClientHandler 已改为调用它）。
        /// </summary>
        private static void TestRefreshHostAsyncOnInterface()
        {
            Console.WriteLine("P0-3 接口防回归");
            var method = typeof(IDomainResolver).GetMethod(nameof(IDomainResolver.RefreshHostAsync));
            Assert(method != null, "IDomainResolver.RefreshHostAsync 存在");
            Assert(method != null && method.GetParameters().Length == 2, "参数为 (host, cancellationToken)");
        }

        private static DohResolver CreateDohResolver()
        {
            return new DohResolver(NullLogger<DohResolver>.Instance);
        }
    }
}
