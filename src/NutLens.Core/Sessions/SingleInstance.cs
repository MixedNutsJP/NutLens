using System;

namespace NutLens.Core.Sessions;

/// <summary>
/// データの置き場 1 つにつきアプリを 1 つに保つ役（ADR-0042）。
///
/// <para>
/// <b>禁じたいのは「プロセスが 2 つあること」ではなく「同じファイルを 2 つが書くこと」。</b>
/// 同じ <c>settings.json</c> を 2 つが書くと、後に保存したほうが勝ち、
/// 片方で変えた設定が黙って消える。
/// </para>
/// <para>
/// 実装は Windows の名前つきミューテックスなので <c>NutLens.App</c> 側（ADR-0002）。
/// </para>
/// </summary>
public interface ISingleInstanceGuard : IDisposable
{
    /// <summary>
    /// このプロセスが最初なら <see langword="true"/>。
    /// <see langword="false"/> なら既に動いているので、<b>呼び出し側は終了する。</b>
    /// </summary>
    bool TryAcquire();

    /// <summary>
    /// 2 つ目の起動から「前に出せ」と合図が来た。
    /// <b>撮影中は応じない</b>（ADR-0042 決定 3。前面に出るとフレームに写り込む）。
    /// </summary>
    event EventHandler? SecondInstanceStarted;
}

/// <summary>
/// 同期オブジェクトの名前を作る（ADR-0042 決定 1）。
///
/// <para>
/// <b>名前にデータの置き場を混ぜる。</b>置き場が違えば衝突しないので、
/// そこまで禁じる理由が無い（保存先は設定で変えられる。ADR-0033 / D-05）。
/// </para>
/// <para>
/// <c>NutLens.Core</c> に置いているのは<b>単体テストで固めるため</b>。
/// 名前の作り方がずれると、別物として扱われて多重起動が復活する。
/// </para>
/// </summary>
public static class SingleInstanceNames
{
    /// <summary>
    /// <c>Local\</c> にする。<b><c>Global\</c> にしない。</b>
    /// 利用者ごとのインストールなので、別の利用者のセッションまで巻き込まない。
    /// </summary>
    private const string Prefix = @"Local\NutLens-";

    public static string Mutex(string dataRoot) => Prefix + "instance-" + Key(dataRoot);

    public static string ActivationEvent(string dataRoot) => Prefix + "activate-" + Key(dataRoot);

    /// <summary>
    /// 置き場から短い印を作る。
    ///
    /// <para>
    /// <b>パスをそのまま名前に使わない。</b>名前つきオブジェクトに
    /// <c>\</c> は使えず、長さにも上限がある。
    /// </para>
    /// <para>
    /// <b>大文字小文字と末尾の <c>\</c> を揃える。</b>Windows のパスは
    /// <c>D:\Data</c> と <c>d:\data\</c> が同じ場所を指すので、
    /// 揃えないと**同じフォルダなのに別物として扱われ、多重起動が通ってしまう**。
    /// </para>
    /// </summary>
    internal static string Key(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);

        string normalized = dataRoot
            .Trim()
            .TrimEnd('\\', '/')
            .ToUpperInvariant();

        byte[] hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(normalized));

        // 16 文字あれば取り違えは起きない。名前の長さの上限に余裕を持たせる。
        return Convert.ToHexString(hash)[..16];
    }
}
