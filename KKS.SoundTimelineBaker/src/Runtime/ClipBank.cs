using System;
using System.Collections.Generic;
using UnityEngine;

namespace KKS.SoundTimelineBaker
{
    /// <summary>
    /// AudioClip → 交错 float 样本的缓存。
    ///
    /// 混音是流式按块推进的，同一个 clip 会在整段里被反复访问，
    /// 所以这里一次性全部解码并在烘培期间持有；开始前先做一次总量预估，
    /// 超过上限就直接拒绝，而不是等到中途 OOM。
    /// </summary>
    internal sealed class ClipBank
    {
        readonly Dictionary<AudioClip, float[]> _samples = new Dictionary<AudioClip, float[]>();

        public long TotalBytes { get; private set; }

        public int Count
        {
            get { return _samples.Count; }
        }

        public static long EstimateBytes(List<AudioClip> clips)
        {
            long total = 0;
            HashSet<AudioClip> seen = new HashSet<AudioClip>();
            for (int i = 0; i < clips.Count; i++)
            {
                AudioClip clip = clips[i];
                if (clip == null || !seen.Add(clip))
                {
                    continue;
                }

                total += (long)clip.samples * clip.channels * 4L;
            }

            return total;
        }

        public bool Preload(List<AudioClip> clips, long maxBytes, out string error)
        {
            error = null;
            _samples.Clear();
            TotalBytes = 0;

            List<AudioClip> unique = new List<AudioClip>();
            HashSet<AudioClip> seen = new HashSet<AudioClip>();
            for (int i = 0; i < clips.Count; i++)
            {
                AudioClip clip = clips[i];
                if (clip != null && seen.Add(clip))
                {
                    unique.Add(clip);
                }
            }

            long estimated = EstimateBytes(unique);
            if (maxBytes > 0 && estimated > maxBytes)
            {
                error = string.Format(
                    "Audio clips need about {0} MB of RAM, above the {1} MB limit. " +
                    "Shorten the range or raise Debug/MaxClipCacheMb.",
                    estimated / (1024 * 1024),
                    maxBytes / (1024 * 1024));
                return false;
            }

            for (int i = 0; i < unique.Count; i++)
            {
                AudioClip clip = unique[i];
                string clipError;
                float[] data = Decode(clip, out clipError);
                if (data == null)
                {
                    error = string.Format("Could not read audio clip '{0}': {1}", clip.name, clipError);
                    return false;
                }

                _samples[clip] = data;
                TotalBytes += data.Length * 4L;
            }

            return true;
        }

        public float[] Get(AudioClip clip)
        {
            float[] data;
            if (clip != null && _samples.TryGetValue(clip, out data))
            {
                return data;
            }

            return null;
        }

        public void Clear()
        {
            _samples.Clear();
            TotalBytes = 0;
        }

        static float[] Decode(AudioClip clip, out string error)
        {
            error = null;

            if (clip.loadType == AudioClipLoadType.Streaming)
            {
                error = "streaming clips cannot be read with AudioClip.GetData";
                return null;
            }

            if (clip.loadState == AudioDataLoadState.Unloaded)
            {
                clip.LoadAudioData();
            }

            if (clip.loadState != AudioDataLoadState.Loaded)
            {
                error = "clip is not loaded (" + clip.loadState + ")";
                return null;
            }

            int frames = clip.samples;
            int channels = clip.channels;
            if (frames <= 0 || channels <= 0)
            {
                error = "clip has no samples";
                return null;
            }

            long count = (long)frames * channels;
            if (count > int.MaxValue)
            {
                error = "clip is too large to decode";
                return null;
            }

            float[] buffer = new float[count];
            if (!clip.GetData(buffer, 0))
            {
                error = "AudioClip.GetData returned false";
                return null;
            }

            return buffer;
        }
    }
}
