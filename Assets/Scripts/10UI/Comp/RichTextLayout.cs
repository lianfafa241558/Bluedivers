using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using FPSGame.Managers;
using TMPro;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.UI;

namespace FPSGame.UI
{
    /// <summary>
    /// 把带 <c>[img="相对路径"]</c> 标记的文本解析成一组 UI 节点，交给父物体上已有的 LayoutGroup 自动排列。
    /// <para>路径相对于 <c>Application.streamingAssetsPath</c>，例如 <c>[img="Tip/Tip01.png"]</c>。</para>
    /// <para>文本节点开启 TMP 富文本；⚠ 富文本标签不要跨 img 标记 —— 每段是独立 TMP 节点，跨段标签会断开。</para>
    /// <para>图片节点用 Image.preserveAspect + LayoutElement 预设比例尺寸，始终按原图长宽比显示。</para>
    /// <para>节点按解析顺序同步创建（保证布局顺序），图片随后异步加载并赋值；重复调用会先清空上一次生成的节点。</para>
    /// </summary>
    [AddComponentMenu("UI/组件/富文本布局")]
    public class RichTextLayout : MonoBehaviour
    {
        private static readonly Regex ImgRegex = new Regex(@"\[img\s*=\s*""([^""]+)""\]");

        [Header("文本")]
        [SerializeField] [InspectorName("字体（空=默认）")] private TMP_FontAsset _fontAsset;
        [SerializeField] [InspectorName("字号")] private float _fontSize = 16f;

        [Header("图片")]
        [SerializeField] [InspectorName("显示宽度（0=原图）")] private float _imageWidth;
        [SerializeField] [InspectorName("最大高度")] private float _maxImageHeight = 400f;

        private readonly List<GameObject> _createdNodes = new List<GameObject>();
        private readonly List<Sprite> _createdSprites = new List<Sprite>();
        private readonly List<Texture2D> _createdTextures = new List<Texture2D>();
        private Coroutine _loadCoroutine;

        /// <summary>
        /// 解析 content 并重建布局内容。图片路径相对于 StreamingAssets；重复调用会先清空上一次生成的节点。
        /// </summary>
        public void SetText(string content)
        {
            if (_loadCoroutine != null)
            {
                StopCoroutine(_loadCoroutine);
                _loadCoroutine = null;
            }
            ClearContent();

            if (string.IsNullOrEmpty(content)) return;

            var jobs = new List<ImageLoadJob>();
            int lastIndex = 0;
            MatchCollection matches = ImgRegex.Matches(content);
            for (int i = 0; i < matches.Count; i++)
            {
                Match match = matches[i];
                if (match.Index > lastIndex)
                {
                    CreateTextNode(content.Substring(lastIndex, match.Index - lastIndex));
                }
                jobs.Add(new ImageLoadJob { Path = match.Groups[1].Value.Trim(), Image = CreateImageNode() });
                lastIndex = match.Index + match.Length;
            }
            if (lastIndex < content.Length)
            {
                CreateTextNode(content.Substring(lastIndex));
            }

            LayoutRebuilder.ForceRebuildLayoutImmediate((RectTransform)transform);
            _loadCoroutine = GameRoot.Instance.StartCoroutine(LoadImages(jobs)); ;
        }

        private IEnumerator LoadImages(List<ImageLoadJob> jobs)
        {
            for (int i = 0; i < jobs.Count; i++)
            {
                ImageLoadJob job = jobs[i];
                string path = Path.Combine(Application.streamingAssetsPath, job.Path);
                using (UnityWebRequest request = UnityWebRequestTexture.GetTexture(path))
                {
                    yield return request.SendWebRequest();
                    if (request.result != UnityWebRequest.Result.Success)
                    {
                        Debug.LogWarning($"[RichTextLayout] 图片加载失败: {job.Path} ({request.error})");
                        continue;
                    }

                    Texture2D texture = DownloadHandlerTexture.GetContent(request);
                    Sprite sprite = Sprite.Create(texture, new Rect(0, 0, texture.width, texture.height), new Vector2(0.5f, 0.5f));
                    _createdTextures.Add(texture);
                    _createdSprites.Add(sprite);
                    job.Image.sprite = sprite;

                    float width = _imageWidth > 0 ? _imageWidth : texture.width;
                    float height = width * texture.height / texture.width;
                    if (_maxImageHeight > 0 && height > _maxImageHeight)
                    {
                        width *= _maxImageHeight / height;
                        height = _maxImageHeight;
                    }
                    var layoutElement = job.Image.GetComponent<LayoutElement>();
                    layoutElement.preferredWidth = width;
                    layoutElement.preferredHeight = height;

                    LayoutRebuilder.ForceRebuildLayoutImmediate((RectTransform)transform);
                }
            }
            _loadCoroutine = null;
        }

        private void CreateTextNode(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;

            var go = new GameObject("Text", typeof(RectTransform), typeof(CanvasRenderer), typeof(TextMeshProUGUI));
            go.transform.SetParent(transform, false);
            var tmp = go.GetComponent<TextMeshProUGUI>();
            tmp.text = text;
            tmp.richText = true;
            if (_fontAsset != null) tmp.font = _fontAsset;
            if (_fontSize > 0) tmp.fontSize = _fontSize;
            tmp.enableWordWrapping = true;
            _createdNodes.Add(go);
        }

        private Image CreateImageNode()
        {
            var go = new GameObject("Image", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image), typeof(LayoutElement));
            go.transform.SetParent(transform, false);
            var image = go.GetComponent<Image>();
            image.preserveAspect = true;
            _createdNodes.Add(go);
            return image;
        }

        private void ClearContent()
        {
            for (int i = 0; i < _createdNodes.Count; i++)
            {
                if (_createdNodes[i] != null) Destroy(_createdNodes[i]);
            }
            _createdNodes.Clear();

            for (int i = 0; i < _createdSprites.Count; i++)
            {
                if (_createdSprites[i] != null) Destroy(_createdSprites[i]);
            }
            _createdSprites.Clear();

            for (int i = 0; i < _createdTextures.Count; i++)
            {
                if (_createdTextures[i] != null) Destroy(_createdTextures[i]);
            }
            _createdTextures.Clear();
        }

        private void OnDestroy()
        {
            if (_loadCoroutine != null)
            {
                StopCoroutine(_loadCoroutine);
                _loadCoroutine = null;
            }
            ClearContent();
        }

        private class ImageLoadJob
        {
            public string Path;
            public Image Image;
        }
    }
}
