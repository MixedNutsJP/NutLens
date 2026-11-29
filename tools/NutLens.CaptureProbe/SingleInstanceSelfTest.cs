using System;
using System.Threading;
using NutLens.Capture.Runtime;
using NutLens.Core.Sessions;

namespace NutLens.CaptureProbe;

/// <summary>
/// 多重起動の見張りの自己診断（ADR-0042）。
///
/// <para>
/// <b>単体テストで守れない。</b>名前つきミューテックスと名前つきイベントは
/// Windows 専用で、テストは <c>net10.0</c>。
/// 名前の作り方だけはテストで固めてあるが、
/// <b>「2 つ目が弾かれるか」「合図が届くか」は本物を作らないと分からない。</b>
/// </para>
/// <para>
/// <b>本物のデータ置き場は使わない。</b>一時フォルダの名前で試すので、
/// 動いているアプリを締め出すことはない。
/// </para>
/// </summary>
internal static class SingleInstanceSelfTest
{
    public static int Run()
    {
        // 実在しないパスでよい。名前を作るだけで、フォルダは触らない。
        string dataRoot = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "NutLens-SelfTest-" + Guid.NewGuid().ToString("N"));

        Console.WriteLine("=== 多重起動の見張り（ADR-0042） ===");
        Console.WriteLine($"置き場（仮）   : {dataRoot}");
        Console.WriteLine($"ミューテックス : {SingleInstanceNames.Mutex(dataRoot)}");
        Console.WriteLine($"合図           : {SingleInstanceNames.ActivationEvent(dataRoot)}");
        Console.WriteLine();

        int failures = 0;

        using ManualResetEventSlim signalled = new(initialState: false);
        using NamedMutexSingleInstanceGuard first = new(dataRoot);

        first.SecondInstanceStarted += (_, _) => signalled.Set();

        bool firstAcquired = first.TryAcquire();
        Console.WriteLine($"1 つ目が取れた : {firstAcquired}");
        failures += Expect(firstAcquired, "1 つ目は取れなければならない");

        // ---- 2 つ目 ----
        //
        // **別のスレッドから試す。**
        // 名前つきミューテックスは<b>所有スレッドからは再取得できる</b>（再入可能）ので、
        // 同じスレッドで試すと 2 つ目も取れてしまい、診断にならない。
        // 別プロセスと同じ条件を作るには、少なくとも別スレッドが要る。
        bool secondAcquired = AcquireOnAnotherThread(dataRoot);
        Console.WriteLine($"2 つ目が取れた : {secondAcquired}（false が正しい）");
        failures += Expect(!secondAcquired, "2 つ目は弾かれなければならない");

        // 合図はスレッドプールから来る。少し待つ。
        bool arrived = signalled.Wait(TimeSpan.FromSeconds(5));
        Console.WriteLine($"合図が届いた   : {arrived}");
        failures += Expect(arrived, "2 つ目の起動が 1 つ目へ届かなければならない");

        // ---- 置き場が違えば通る（決定 1） ----
        bool otherAcquired = AcquireOnAnotherThread(dataRoot + "-other");
        Console.WriteLine($"別の置き場     : {otherAcquired}（true が正しい）");
        failures += Expect(otherAcquired, "置き場が違えば動かせなければならない");

        Console.WriteLine();

        if (failures == 0)
        {
            Console.WriteLine("すべて想定どおりでした。");
            return 0;
        }

        Console.Error.WriteLine($"{failures} 件が想定と違いました。");
        return 1;
    }

    /// <summary>
    /// 別のスレッドで取ってみる。
    /// <b>同じスレッドでは再取得できてしまう</b>ので、ここを分けないと診断にならない。
    /// </summary>
    private static bool AcquireOnAnotherThread(string dataRoot)
    {
        bool acquired = false;

        Thread thread = new(() =>
        {
            using NamedMutexSingleInstanceGuard guard = new(dataRoot);
            acquired = guard.TryAcquire();
        });

        thread.Start();
        thread.Join();

        return acquired;
    }

    private static int Expect(bool condition, string what)
    {
        if (condition)
        {
            return 0;
        }

        Console.Error.WriteLine($"  × {what}");
        return 1;
    }
}
