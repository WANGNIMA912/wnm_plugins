using System.Collections.Generic;
using Studio;
using Studio.Sound;
using UnityEngine;

namespace KKS.SoundTimelineBaker
{
    /// <summary>
    /// 从 dicObjectCtrl 里挑出带 SEComponent 的物品。
    /// 只读场景状态，不做任何修改——这正是离线解算方案相对「真播一遍」的
    /// 最大好处：烘培前后场景完全一样。
    /// </summary>
    internal static class SceneScanner
    {
        public static List<BakeTarget> Collect(bool includeUncontrolled, out int controlledCount, out int skippedNoClip, out string error)
        {
            error = null;
            controlledCount = 0;
            skippedNoClip = 0;

            Studio.Studio studio = Studio.Studio.Instance;
            if (studio == null)
            {
                error = "Studio is not ready";
                return null;
            }

            Dictionary<ObjectCtrlInfo, List<BoolKey>> enabledMap = TimelineBridge.ReadObjectEnabledMap();

            List<BakeTarget> targets = new List<BakeTarget>();
            List<int> order = new List<int>(studio.dicObjectCtrl.Keys);
            order.Sort();

            for (int i = 0; i < order.Count; i++)
            {
                int dicKey = order[i];
                OCIItem oci = studio.dicObjectCtrl[dicKey] as OCIItem;
                if (oci == null)
                {
                    continue;
                }

                SEComponent se = oci.seComponent;
                if (se == null)
                {
                    continue;
                }

                AudioClip clip = se.Clip;
                if (clip == null)
                {
                    skippedNoClip++;
                    continue;
                }

                List<BoolKey> keys;
                bool controlled = enabledMap.TryGetValue(oci, out keys) && keys != null && keys.Count > 0;
                if (controlled)
                {
                    controlledCount++;
                }
                else
                {
                    keys = null;
                    if (!includeUncontrolled)
                    {
                        continue;
                    }
                }

                BakeTarget target = new BakeTarget();
                target.DicKey = dicKey;
                target.Oci = oci;
                target.Se = se;
                target.Clip = clip;
                target.IsLoop = se.IsLoop;
                target.Volume = se.Volume;
                target.Controlled = controlled;
                target.Keys = keys;
                target.Name = ResolveName(oci);
                target.InitialVisible = oci.treeNodeObject != null ? oci.treeNodeObject.visible : oci.visible;
                target.InitialEnabled = se.enabled;

                var rolloff = se.RolloffDistance;
                target.MinDistance = rolloff.min;
                target.MaxDistance = rolloff.max;
                target.LinearRolloff = se.DecayType == SEComponent.RolloffType.線形;

                // SEComponent.Update 每帧把 _audioSource.transform.position 同步成
                // this.transform.position，所以 **se.transform.position 才是真实发声位置**；
                // oci.objectItem.transform 只在物品根节点没被 Timeline 单独偏移时一致。
                target.Position = se.transform.position;

                targets.Add(target);
            }

            return targets;
        }

        static string ResolveName(OCIItem oci)
        {
            string name = null;
            if (oci.treeNodeObject != null)
            {
                name = oci.treeNodeObject.textName;
            }

            if (string.IsNullOrEmpty(name) && oci.objectItem != null)
            {
                name = oci.objectItem.name;
            }

            if (string.IsNullOrEmpty(name))
            {
                name = "Item";
            }

            return name;
        }
    }
}