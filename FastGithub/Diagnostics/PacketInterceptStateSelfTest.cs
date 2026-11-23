using FastGithub.Configuration;
using FastGithub.PacketIntercept;
using System;

namespace FastGithub.Diagnostics
{
    /// <summary>
    /// 透明拦截运行态状态机与冲突恢复幂等门控自检。
    /// </summary>
    internal static class PacketInterceptStateSelfTest
    {
        public static int Run()
        {
            var failed = 0;
            failed += Verify("非 Windows 平台返回 unsupported", NonWindowsIsUnsupported());
            failed += Verify("Windows 初始状态为 starting", WindowsStartsInStarting());
            failed += Verify("DNS 激活且所有端口直听（无需 TCP 改写）时进入 transparent", DnsActiveWithNoTcpRedirectIsTransparent());
            failed += Verify("多个 TCP 端口改写全部激活后才进入 transparent", MultipleTcpRedirectsRequireAllActive());
            failed += Verify("单个 TCP 拦截器失败时立即进入 degraded（不被其它正常拦截器掩盖）", PartialTcpFailureMarksDegraded());
            failed += Verify("DNS 拦截器失败时立即进入 degraded 并保留错误摘要", DnsFailureMarksDegraded());
            failed += Verify("已降级状态在停机时不被 stopped 覆写", DegradedStateSurvivesStop());
            failed += Verify("正常拦截态停机后进入 stopped", ActiveStateTransitionsToStopped());
            failed += Verify("冲突恢复门控：未 Solve 不恢复，降级回滚后 StopAsync 不重复恢复", ConflictRestoreGateIsIdempotent());
            return failed;
        }

        private static bool NonWindowsIsUnsupported()
        {
            var tracker = new PacketInterceptTracker(isSupported: false);
            tracker.MarkDnsActive();
            tracker.ConfigureTcpRedirects(0);
            var snapshot = tracker.GetSnapshot();
            return snapshot.Mode == PacketInterceptSnapshot.ModeUnsupported &&
                snapshot.DnsStatus == PacketInterceptSnapshot.StatusUnsupported &&
                snapshot.TcpStatus == PacketInterceptSnapshot.StatusUnsupported &&
                snapshot.IsTransparentActive == false &&
                snapshot.IsDegraded == false;
        }

        private static bool WindowsStartsInStarting()
        {
            var tracker = new PacketInterceptTracker(isSupported: true);
            var snapshot = tracker.GetSnapshot();
            return snapshot.Mode == PacketInterceptSnapshot.ModeStarting &&
                snapshot.DnsStatus == PacketInterceptSnapshot.StatusStarting &&
                snapshot.TcpStatus == PacketInterceptSnapshot.StatusStarting &&
                snapshot.IsTransparentActive == false &&
                snapshot.IsDegraded == false;
        }

        private static bool DnsActiveWithNoTcpRedirectIsTransparent()
        {
            var tracker = new PacketInterceptTracker(isSupported: true);
            tracker.ConfigureTcpRedirects(0);
            if (tracker.GetSnapshot().Mode != PacketInterceptSnapshot.ModeStarting)
            {
                return false;
            }

            tracker.MarkDnsActive();
            var snapshot = tracker.GetSnapshot();
            return snapshot.Mode == PacketInterceptSnapshot.ModeTransparent &&
                snapshot.DnsStatus == PacketInterceptSnapshot.StatusActive &&
                snapshot.TcpStatus == PacketInterceptSnapshot.StatusNotNeeded &&
                snapshot.IsTransparentActive &&
                snapshot.IsDegraded == false;
        }

        private static bool MultipleTcpRedirectsRequireAllActive()
        {
            var tracker = new PacketInterceptTracker(isSupported: true);
            tracker.MarkDnsActive();
            tracker.ConfigureTcpRedirects(2);
            tracker.MarkTcpInterceptorActive("HttpInterceptor(80->81)");

            var partial = tracker.GetSnapshot();
            if (partial.Mode != PacketInterceptSnapshot.ModeStarting ||
                partial.ActiveTcpRedirectCount != 1 ||
                partial.ExpectedTcpRedirectCount != 2)
            {
                return false;
            }

            tracker.MarkTcpInterceptorActive("HttpsInterceptor(443->444)");
            var ready = tracker.GetSnapshot();
            return ready.Mode == PacketInterceptSnapshot.ModeTransparent &&
                ready.TcpStatus == PacketInterceptSnapshot.StatusActive &&
                ready.ActiveTcpRedirectCount == 2 &&
                ready.IsTransparentActive;
        }

        private static bool PartialTcpFailureMarksDegraded()
        {
            var tracker = new PacketInterceptTracker(isSupported: true);
            tracker.MarkDnsActive();
            tracker.ConfigureTcpRedirects(2);
            tracker.MarkTcpInterceptorActive("HttpInterceptor(80->81)");
            tracker.MarkTcpInterceptorDegraded("HttpsInterceptor(443->444)", "Access is denied\r\n");

            var snapshot = tracker.GetSnapshot();
            return snapshot.Mode == PacketInterceptSnapshot.ModeDegraded &&
                snapshot.TcpStatus == PacketInterceptSnapshot.StatusDegraded &&
                snapshot.IsDegraded &&
                snapshot.IsTransparentActive == false &&
                snapshot.TcpError == "HttpsInterceptor(443->444): Access is denied";
        }

        private static bool DnsFailureMarksDegraded()
        {
            var tracker = new PacketInterceptTracker(isSupported: true);
            tracker.ConfigureTcpRedirects(0);
            tracker.MarkDnsDegraded("WinDivert open failed");

            var snapshot = tracker.GetSnapshot();
            return snapshot.Mode == PacketInterceptSnapshot.ModeDegraded &&
                snapshot.DnsStatus == PacketInterceptSnapshot.StatusDegraded &&
                snapshot.DnsError == "WinDivert open failed" &&
                snapshot.IsDegraded;
        }

        private static bool DegradedStateSurvivesStop()
        {
            var tracker = new PacketInterceptTracker(isSupported: true);
            tracker.ConfigureTcpRedirects(0);
            tracker.MarkDnsDegraded("blocked by AV");
            tracker.MarkDnsStopped();
            tracker.MarkTcpStopped();

            var snapshot = tracker.GetSnapshot();
            return snapshot.Mode == PacketInterceptSnapshot.ModeDegraded &&
                snapshot.DnsStatus == PacketInterceptSnapshot.StatusDegraded &&
                snapshot.DnsError == "blocked by AV";
        }

        private static bool ActiveStateTransitionsToStopped()
        {
            var tracker = new PacketInterceptTracker(isSupported: true);
            tracker.ConfigureTcpRedirects(1);
            tracker.MarkDnsActive();
            tracker.MarkTcpInterceptorActive("HttpsInterceptor(443->444)");
            tracker.MarkDnsStopped();
            tracker.MarkTcpStopped();

            var snapshot = tracker.GetSnapshot();
            return snapshot.Mode == PacketInterceptSnapshot.ModeStopped &&
                snapshot.DnsStatus == PacketInterceptSnapshot.StatusStopped &&
                snapshot.TcpStatus == PacketInterceptSnapshot.StatusStopped;
        }

        private static bool ConflictRestoreGateIsIdempotent()
        {
            var gate = new ConflictRestoreGate();
            if (gate.TryAcquireRestore())
            {
                return false;
            }

            gate.MarkSolved();
            var firstRestore = gate.TryAcquireRestore();
            var duplicateRestore = gate.TryAcquireRestore();
            return firstRestore && duplicateRestore == false;
        }

        private static int Verify(string name, bool passed)
        {
            Console.WriteLine(passed ? $"  OK   {name}" : $"  FAIL {name}");
            return passed ? 0 : 1;
        }
    }
}
