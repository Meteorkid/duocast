using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DuoCast.Audio;

/// <summary>
/// 可指定缓冲长度的回环采集。
///
/// 为什么不直接用 NAudio 的 <c>WasapiLoopbackCapture</c>：
///   它的构造函数把采集缓冲长度写死成 100 ms（驱动常压到 60 ms），而这一层缓冲
///   直接决定了「两次回调之间环形缓冲要凭空撑过多久」。一块 60 ms 意味着水位只有
///   60 ms 时，每逢回调间隙必然见底——实测每秒欠载 20–40 ms，且只在非默认声卡那几路
///   暴露（默认声卡那路与采集同源，回调停顿时它自己也不拉数据，反而看不出来）。
///
///   基类 <see cref="WasapiCapture"/> 的缓冲长度是构造参数，回环标志又是
///   <c>protected virtual GetAudioClientStreamFlags()</c>，所以在这里补上即可。
/// </summary>
public sealed class LoopbackCapture : WasapiCapture
{
    public LoopbackCapture(MMDevice renderDevice, int bufferMilliseconds = 20, bool useEventSync = true)
        : base(renderDevice, useEventSync, bufferMilliseconds)
    {
    }

    /// <summary>渲染端回环采集：加上 Loopback 标志，其余标志沿用基类。</summary>
    protected override AudioClientStreamFlags GetAudioClientStreamFlags()
        => AudioClientStreamFlags.Loopback | base.GetAudioClientStreamFlags();
}
