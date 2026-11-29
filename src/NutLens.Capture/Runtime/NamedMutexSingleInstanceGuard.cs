using System;
using System.Threading;
using NutLens.Core.Sessions;

namespace NutLens.Capture.Runtime;

/// <summary>
/// 名前つきミューテックスで多重起動を止める（ADR-0042）。
///
/// <para>
/// 名前つきミューテックスと名前つきイベントは Windows でしか意味を持たないので、
/// 実装はここ（抽象は <c>NutLens.Core</c>。ADR-0002）。
/// <c>HotkeyService</c> や <c>CredentialManagerSecretStore</c> と同じ、OS に触る実装の置き場。
/// </para>
/// </summary>
public sealed class NamedMutexSingleInstanceGuard : ISingleInstanceGuard
{
    private readonly string mutexName;
    private readonly string eventName;

    private Mutex? mutex;
    private EventWaitHandle? activation;
    private RegisteredWaitHandle? registration;
    private bool disposed;

    public NamedMutexSingleInstanceGuard(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);

        this.mutexName = SingleInstanceNames.Mutex(dataRoot);
        this.eventName = SingleInstanceNames.ActivationEvent(dataRoot);
    }

    public event EventHandler? SecondInstanceStarted;

    public bool TryAcquire()
    {
        ObjectDisposedException.ThrowIf(this.disposed, this);

        this.mutex = new Mutex(initiallyOwned: false, this.mutexName);

        bool acquired;
        try
        {
            acquired = this.mutex.WaitOne(TimeSpan.Zero, exitContext: false);
        }
        catch (AbandonedMutexException)
        {
            // **ここを握り潰すと、1 回落ちた後に二度と起動しなくなる**（ADR-0042 決定 4）。
            // この例外は「取れなかった」ではなく
            // 「取れたが、前の持ち主が解放せずに死んだ」という意味。
            acquired = true;
        }

        if (!acquired)
        {
            // 既に動いている。**黙って終わらない**（決定 2）。
            // 先に動いているほうへ「前に出せ」と伝えてから、呼び出し側が終了する。
            this.SignalFirstInstance();
            return false;
        }

        this.StartListening();
        return true;
    }

    /// <summary>
    /// 2 つ目の起動から呼ぶ。<b>失敗しても例外を外へ出さない。</b>
    /// ここで落ちると「起動したのにエラーだけ出る」という一番分かりにくい形になる。
    /// </summary>
    private void SignalFirstInstance()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(this.eventName, out EventWaitHandle? existing))
            {
                using (existing)
                {
                    existing.Set();
                }
            }
        }
        catch (Exception exception) when (exception is WaitHandleCannotBeOpenedException
            or UnauthorizedAccessException
            or System.IO.IOException)
        {
            // 合図が届かなくても、2 つ目が終わること自体は変わらない。
        }
    }

    /// <summary>
    /// 合図を待つ。<b>専用のスレッドを作らない。</b>
    /// <see cref="ThreadPool.RegisterWaitForSingleObject(WaitHandle, WaitOrTimerCallback, object, int, bool)"/>
    /// なら、待っている間スレッドを 1 本占有しない。
    /// </summary>
    private void StartListening()
    {
        this.activation = new EventWaitHandle(
            initialState: false,
            EventResetMode.AutoReset,
            this.eventName);

        this.registration = ThreadPool.RegisterWaitForSingleObject(
            this.activation,
            (_, _) => this.SecondInstanceStarted?.Invoke(this, EventArgs.Empty),
            state: null,
            millisecondsTimeOutInterval: Timeout.Infinite,
            executeOnlyOnce: false);
    }

    public void Dispose()
    {
        if (this.disposed)
        {
            return;
        }

        this.disposed = true;

        this.registration?.Unregister(waitObject: null);
        this.registration = null;

        this.activation?.Dispose();
        this.activation = null;

        if (this.mutex is Mutex held)
        {
            try
            {
                held.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // 取れていなかった（2 つ目のプロセス）。離すものが無いだけ。
            }

            held.Dispose();
            this.mutex = null;
        }
    }
}
