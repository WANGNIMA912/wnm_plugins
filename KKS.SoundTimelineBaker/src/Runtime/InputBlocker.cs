using UnityEngine;
using UnityEngine.UI;

namespace KKS.SoundTimelineBaker
{
    /// <summary>
    /// 透明 UGUI 遮罩：盖在 IMGUI 窗口下面，让 Studio 的相机 / Gizmo 认为指针在 UI 上。
    /// Studio.CameraControl 用 EventSystem.IsPointerOverGameObject() 判断，GuideMove 的拖拽
    /// 也走 UGUI 事件，所以这一层能同时挡住两者；IMGUI 与 UGUI 互不干扰，窗口自身仍能收点击。
    /// </summary>
    internal static class InputBlocker
    {
        static Canvas _canvas;
        static Image _image;
        static Rect _guiRect;
        static bool _active;

        public static void SetRect(Rect guiRect, bool visible)
        {
            _guiRect = guiRect;
            _active = visible;

            if (!visible)
            {
                if (_image != null)
                {
                    _image.enabled = false;
                }

                return;
            }

            EnsureCreated();
            if (_image == null)
            {
                return;
            }

            _image.enabled = true;

            RectTransform rect = _image.rectTransform;
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.zero;
            rect.pivot = Vector2.zero;
            rect.anchoredPosition = new Vector2(guiRect.x, Screen.height - guiRect.y - guiRect.height);
            rect.sizeDelta = new Vector2(Mathf.Max(1f, guiRect.width), Mathf.Max(1f, guiRect.height));
        }

        public static void Release()
        {
            _active = false;

            if (_image != null)
            {
                _image.enabled = false;
            }
        }

        /// <summary>插件卸载时把 Canvas 整个销毁，免得留一个孤儿对象。</summary>
        public static void Destroy()
        {
            _active = false;

            if (_canvas != null)
            {
                Object.Destroy(_canvas.gameObject);
            }

            _canvas = null;
            _image = null;
        }

        static void EnsureCreated()
        {
            if (_image != null)
            {
                return;
            }

            GameObject root = new GameObject("KKS_STB_InputBlocker");
            Object.DontDestroyOnLoad(root);

            _canvas = root.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _canvas.sortingOrder = 30000;

            root.AddComponent<GraphicRaycaster>();

            GameObject mask = new GameObject("Mask");
            mask.transform.SetParent(root.transform, false);

            _image = mask.AddComponent<Image>();
            _image.color = new Color(0f, 0f, 0f, 0f);
            _image.raycastTarget = true;

            RectTransform rect = _image.rectTransform;
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.zero;
            rect.pivot = Vector2.zero;
            rect.anchoredPosition = Vector2.zero;
            rect.sizeDelta = new Vector2(1f, 1f);
        }
    }
}