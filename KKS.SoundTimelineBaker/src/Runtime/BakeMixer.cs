using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace KKS.SoundTimelineBaker
{
    /// <summary>
    /// 流式混音 + 32-bit float WAV 写出。
    ///
    /// 输入实例的时间都是「相对输出起点」的秒，混音器不关心这些秒是
    /// 关键帧解算来的还是真播采样来的。
    ///
    /// 两条增益路径：
    ///  - 静态：实例带有已经算好的 inst.Gains（① 关键帧解算）；
    ///  - 动态：实例带 CaptureTrack（② 采集合成），按采集帧分段、段内线性插值，
    ///    每段的相机与声源位置都重新求一次（§8.3）。
    ///
    /// 32f 直接累加不削波、不归一化。
    /// </summary>
    internal static class BakeMixer
    {
        const int BlockFrames = 4096;
        const int BlocksPerYield = 8;
        const int HeaderBytes = 44;
        const int MaxDynamicChannels = 8;

        public static IEnumerator WriteWav(
            BakeRequest request,
            List<BakeInstance> instances,
            double totalSeconds,
            ClipBank bank,
            Func<bool> isCancelled,
            Action<float, string> onProgress,
            Action<string> onDone,
            Action<string> onError)
        {
            int channels = request.ChannelCount;
            int sampleRate = request.SampleRate;

            long totalFrames = (long)Math.Ceiling(totalSeconds * sampleRate);
            if (totalFrames <= 0)
            {
                onError("The selected range produces an empty file.");
                yield break;
            }

            long dataBytes = totalFrames * channels * 4L;
            if (dataBytes + HeaderBytes > uint.MaxValue)
            {
                onError(string.Format(
                    "Output would be {0} bytes, which exceeds the 4 GB WAV limit. " +
                    "Use fewer channels, a lower sample rate, or a shorter range.",
                    dataBytes + HeaderBytes));
                yield break;
            }

            // 每个实例先绑定好样本数组，混音循环里不再查字典。
            for (int i = 0; i < instances.Count; i++)
            {
                instances[i].Samples = bank.Get(instances[i].Clip);
            }

            FileStream stream = null;
            string error = null;

            try
            {
                try
                {
                    string dir = Path.GetDirectoryName(request.OutputPath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    stream = new FileStream(request.OutputPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
                }
                catch (Exception e)
                {
                    onError("Could not create the output file: " + e.Message);
                    yield break;
                }

                try
                {
                    WriteHeader(stream, channels, sampleRate, 0u);
                }
                catch (Exception e)
                {
                    onError("Could not write the WAV header: " + e.Message);
                    yield break;
                }

                float[] mix = new float[BlockFrames * channels];
                byte[] bytes = new byte[BlockFrames * channels * 4];
                int sinceYield = 0;
                long written = 0;

                while (written < totalFrames)
                {
                    int frames = (int)Math.Min(BlockFrames, totalFrames - written);
                    int samples = frames * channels;

                    Array.Clear(mix, 0, samples);

                    for (int i = 0; i < instances.Count; i++)
                    {
                        MixInto(instances[i], written, frames, mix, channels, sampleRate, totalFrames, request);
                    }

                    Buffer.BlockCopy(mix, 0, bytes, 0, samples * 4);

                    try
                    {
                        stream.Write(bytes, 0, samples * 4);
                    }
                    catch (Exception e)
                    {
                        error = "Could not write audio data: " + e.Message;
                        break;
                    }

                    written += frames;
                    sinceYield++;

                    if (isCancelled != null && isCancelled())
                    {
                        yield break;
                    }

                    if (sinceYield >= BlocksPerYield)
                    {
                        sinceYield = 0;
                        onProgress((float)(written / (double)totalFrames), null);
                        yield return null;
                    }
                }

                if (error == null && written < totalFrames)
                {
                    error = "The output file was shorter than expected.";
                }

                if (error == null)
                {
                    try
                    {
                        long dataSize = totalFrames * channels * 4L;
                        stream.Seek(4, SeekOrigin.Begin);
                        WriteUInt32(stream, (uint)(HeaderBytes - 8 + dataSize));
                        stream.Seek(40, SeekOrigin.Begin);
                        WriteUInt32(stream, (uint)dataSize);
                        stream.Flush();
                    }
                    catch (Exception e)
                    {
                        error = "Could not finalize the WAV header: " + e.Message;
                    }
                }

                if (error == null)
                {
                    onProgress(1f, null);
                }
            }
            finally
            {
                if (stream != null)
                {
                    try
                    {
                        stream.Dispose();
                    }
                    catch
                    {
                        // 关闭失败不值得让整个烘培挂掉，下面的 error 路径已经覆盖写入失败。
                    }

                    stream = null;
                }
            }

            if (error != null)
            {
                onError(error);
                yield break;
            }

            onDone(request.OutputPath);
        }

        /// <summary>动态增益的临时数组。固定 8 声道（ChannelMode 上限），只在类型初始化时分配一次。</summary>
        static readonly float[] DynamicGain0 = new float[MaxDynamicChannels];
        static readonly float[] DynamicGain1 = new float[MaxDynamicChannels];

        static void MixInto(
            BakeInstance instance,
            long blockStart,
            int frames,
            float[] mix,
            int outChannels,
            int sampleRate,
            long totalFrames,
            BakeRequest request)
        {
            float[] source = instance.Samples;
            AudioClip clip = instance.Clip;
            if (source == null || clip == null)
            {
                return;
            }

            int srcFrames = clip.samples;
            int srcChannels = clip.channels;
            if (srcFrames <= 0 || srcChannels <= 0)
            {
                return;
            }

            // 采集模式：3D 增益逐帧重算。不满足条件时退回静态路径（起点快照增益）。
            if (instance.Track != null && instance.Track.FrameCount > 0 && outChannels <= MaxDynamicChannels)
            {
                MixIntoDynamic(instance, blockStart, frames, mix, outChannels, sampleRate, totalFrames, request);
                return;
            }

            // 实例时间已经是「相对输出起点」的秒，所以这里全部是相对量，
            // 不会再出现「绝对 dsp 时间和相对时间混用导致整段后移」的坑。
            long startFrame;
            long low;
            long high;
            ResolveFrameRange(instance, blockStart, frames, sampleRate, totalFrames, out startFrame, out low, out high);
            if (high <= low)
            {
                return;
            }

            double srcRate = clip.frequency;
            float amplitude = instance.Amplitude;
            float[] gains = instance.Gains;
            bool loop = instance.Loop;
            bool stereoSource = srcChannels >= 2;

            for (long frame = low; frame < high; frame++)
            {
                double sourcePos = (frame - startFrame) / (double)sampleRate * srcRate;
                if (sourcePos < 0.0)
                {
                    continue;
                }

                if (loop)
                {
                    if (sourcePos >= srcFrames)
                    {
                        sourcePos -= Math.Floor(sourcePos / srcFrames) * srcFrames;
                    }
                }
                else if (sourcePos >= srcFrames)
                {
                    break;
                }

                int index0 = (int)sourcePos;
                if (index0 < 0)
                {
                    index0 = 0;
                }
                else if (index0 >= srcFrames)
                {
                    index0 = srcFrames - 1;
                }

                int index1 = index0 + 1;
                if (index1 >= srcFrames)
                {
                    index1 = loop ? 0 : index0;
                }

                float frac = (float)(sourcePos - index0);
                if (frac < 0f)
                {
                    frac = 0f;
                }
                else if (frac > 1f || index1 == index0)
                {
                    frac = index1 == index0 ? 0f : 1f;
                }

                int outBase = (int)(frame - blockStart) * outChannels;

                if (stereoSource)
                {
                    // 立体声素材本身已经带左右信息，只进前两个声道，不做方位展开。
                    int a = index0 * srcChannels;
                    int b = index1 * srcChannels;

                    float gainLeft = gains != null && gains.Length > 0 ? gains[0] : amplitude;
                    float gainRight = gains != null && gains.Length > 1 ? gains[1] : gainLeft;

                    mix[outBase] += Lerp(source[a], source[b], frac) * gainLeft;
                    if (outChannels > 1)
                    {
                        mix[outBase + 1] += Lerp(source[a + 1], source[b + 1], frac) * gainRight;
                    }
                }
                else
                {
                    float mono = Lerp(source[index0], source[index1], frac);

                    if (gains != null)
                    {
                        for (int c = 0; c < outChannels; c++)
                        {
                            float gain = c < gains.Length ? gains[c] : 0f;
                            if (gain != 0f)
                            {
                                mix[outBase + c] += mono * gain;
                            }
                        }
                    }
                    else
                    {
                        mix[outBase] += mono * amplitude;
                        if (outChannels > 1)
                        {
                            mix[outBase + 1] += mono * amplitude;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// 帧区间换算（§8.2，四步齐全：EndSec&lt;0、两处钳制、totalFrames 由 Ceiling 决定）。
        /// 静态与动态两条路径共用同一段代码，避免「缺一步就错位」。
        /// </summary>
        static void ResolveFrameRange(
            BakeInstance instance,
            long blockStart,
            int frames,
            int sampleRate,
            long totalFrames,
            out long startFrame,
            out long low,
            out long high)
        {
            startFrame = (long)Math.Round(instance.StartSec * sampleRate);
            long endFrame = instance.EndSec < 0.0
                ? totalFrames
                : (long)Math.Round(instance.EndSec * sampleRate);

            if (startFrame < 0L)
            {
                startFrame = 0L;
            }

            if (endFrame > totalFrames)
            {
                endFrame = totalFrames;
            }

            low = Math.Max(startFrame, blockStart);
            high = Math.Min(endFrame, blockStart + frames);
        }

        static double TimeOf(long frame, int sampleRate)
        {
            return frame / (double)sampleRate;
        }

        static long FrameOf(double seconds, int sampleRate)
        {
            // 与 StartSec / EndSec 的换算用同一种取整，段边界才不会和音频帧错开。
            return (long)Math.Round(seconds * sampleRate);
        }

        /// <summary>
        /// 动态增益混音（§8.3）：采集帧是段边界，段内对增益做线性插值。
        ///
        /// 两个致命点：
        ///  1. 非循环素材播完必须 <b>return</b> 而不是 break —— break 只跳出内层 for，
        ///     外层 while 的 cur 不前进，会构成同步死循环（整帧冻结，S2）；
        ///  2. 插值系数 k 必须 Clamp01 —— StartSec = 0 时 t0 可能晚于当前帧，
        ///     k 为负数会把增益外推出负值（相位反转 / 爆音，S3）。
        /// </summary>
        static void MixIntoDynamic(
            BakeInstance instance,
            long blockStart,
            int frames,
            float[] mix,
            int outChannels,
            int sampleRate,
            long totalFrames,
            BakeRequest request)
        {
            long startFrame;
            long low;
            long high;
            ResolveFrameRange(instance, blockStart, frames, sampleRate, totalFrames, out startFrame, out low, out high);
            if (high <= low)
            {
                return;
            }

            CaptureTrack track = instance.Track;
            float[] g0 = DynamicGain0;
            float[] g1 = DynamicGain1;

            int seg = track.IndexAtOrBefore(TimeOf(low, sampleRate));
            if (seg < 0)
            {
                seg = 0;
            }

            float[] source = instance.Samples;
            double srcRate = instance.Clip.frequency;
            int srcFrames = instance.Clip.samples;
            int srcChannels = instance.Clip.channels;
            bool loop = instance.Loop;
            bool stereoSource = srcChannels >= 2;
            int frameCount = track.FrameCount;

            long cur = low;

            // 整个块内只用一次游标推进（G9：不对每个实例每帧重复求 gain0/gain1）。
            while (cur < high)
            {
                if (seg >= frameCount)
                {
                    seg = frameCount - 1;
                }

                double t0 = track.FrameTime(seg);
                bool hasNext = seg + 1 < frameCount;
                double t1 = hasNext ? track.FrameTime(seg + 1) : t0;

                long segEnd = hasNext ? Math.Min(high, FrameOf(t1, sampleRate)) : high;
                if (segEnd <= cur)
                {
                    // 同一时间戳（dspTime 量化导致）退化成零长段时的容错（G4）。
                    seg++;
                    continue;
                }

                CameraState camera0 = track.CameraAtFrame(seg);
                CameraState camera1 = hasNext ? track.CameraAtFrame(seg + 1) : camera0;

                Vector3 p0;
                if (!track.TrySourceAt(instance.DicKey, t0, out p0))
                {
                    p0 = instance.Spatial.FallbackPosition;
                }

                Vector3 p1;
                if (!track.TrySourceAt(instance.DicKey, t1, out p1))
                {
                    p1 = p0;
                }

                SpatialMixer.Evaluate(camera0, p0, instance.Spatial, request, g0);
                SpatialMixer.Evaluate(camera1, p1, instance.Spatial, request, g1);

                double span = t1 - t0;
                if (span < 1e-9)
                {
                    span = 1e-9;
                }

                for (; cur < segEnd; cur++)
                {
                    double sourcePos = (cur - startFrame) / (double)sampleRate * srcRate;
                    if (sourcePos < 0.0)
                    {
                        continue;
                    }

                    if (loop)
                    {
                        if (sourcePos >= srcFrames)
                        {
                            sourcePos -= Math.Floor(sourcePos / srcFrames) * srcFrames;
                        }
                    }
                    else if (sourcePos >= srcFrames)
                    {
                        // ★ return，不是 break（S2 / §8.4）：该实例余下帧全部静音。
                        return;
                    }

                    int index0 = (int)sourcePos;
                    if (index0 < 0)
                    {
                        index0 = 0;
                    }
                    else if (index0 >= srcFrames)
                    {
                        index0 = srcFrames - 1;
                    }

                    int index1 = index0 + 1;
                    if (index1 >= srcFrames)
                    {
                        index1 = loop ? 0 : index0;
                    }

                    float frac = (float)(sourcePos - index0);
                    if (frac < 0f)
                    {
                        frac = 0f;
                    }
                    else if (frac > 1f || index1 == index0)
                    {
                        frac = index1 == index0 ? 0f : 1f;
                    }

                    // S3：必须 Clamp01，否则 t0 > 当前帧时会外推出负增益。
                    float k = (float)((TimeOf(cur, sampleRate) - t0) / span);
                    if (k < 0f)
                    {
                        k = 0f;
                    }
                    else if (k > 1f)
                    {
                        k = 1f;
                    }

                    int outBase = (int)(cur - blockStart) * outChannels;

                    if (stereoSource)
                    {
                        int a = index0 * srcChannels;
                        int b = index1 * srcChannels;

                        mix[outBase] += Lerp(source[a], source[b], frac) * Lerp(g0[0], g1[0], k);
                        if (outChannels > 1)
                        {
                            mix[outBase + 1] += Lerp(source[a + 1], source[b + 1], frac) * Lerp(g0[1], g1[1], k);
                        }
                    }
                    else
                    {
                        float mono = Lerp(source[index0], source[index1], frac);
                        for (int c = 0; c < outChannels; c++)
                        {
                            float gain = Lerp(g0[c], g1[c], k);
                            if (gain != 0f)
                            {
                                mix[outBase + c] += mono * gain;
                            }
                        }
                    }
                }

                seg++;
            }
        }

        static float Lerp(float a, float b, float t)
        {
            return a + (b - a) * t;
        }

        static void WriteHeader(Stream stream, int channels, int sampleRate, uint dataBytes)
        {
            WriteTag(stream, "RIFF");
            WriteUInt32(stream, (uint)(HeaderBytes - 8) + dataBytes);
            WriteTag(stream, "WAVE");
            WriteTag(stream, "fmt ");
            WriteUInt32(stream, 16u);
            WriteUInt16(stream, 3);                       // IEEE float
            WriteUInt16(stream, (ushort)channels);
            WriteUInt32(stream, (uint)sampleRate);
            WriteUInt32(stream, (uint)(sampleRate * channels * 4));
            WriteUInt16(stream, (ushort)(channels * 4));
            WriteUInt16(stream, 32);
            WriteTag(stream, "data");
            WriteUInt32(stream, dataBytes);
        }

        static void WriteTag(Stream stream, string tag)
        {
            for (int i = 0; i < 4; i++)
            {
                stream.WriteByte((byte)tag[i]);
            }
        }

        static void WriteUInt32(Stream stream, uint value)
        {
            stream.WriteByte((byte)(value & 0xFF));
            stream.WriteByte((byte)((value >> 8) & 0xFF));
            stream.WriteByte((byte)((value >> 16) & 0xFF));
            stream.WriteByte((byte)((value >> 24) & 0xFF));
        }

        static void WriteUInt16(Stream stream, ushort value)
        {
            stream.WriteByte((byte)(value & 0xFF));
            stream.WriteByte((byte)((value >> 8) & 0xFF));
        }
    }
}