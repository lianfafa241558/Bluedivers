using UnityEngine;
using FPSGame.DayNightSystem;

namespace FPSGame.Rendering
{

/// <summary>
/// 贴片云（billboard 云朵）：在相机周围的地平线环带上分布若干云朵贴片，
/// 补充程序化云层缺少的"成团积云"轮廓。默认关闭。
/// <para>
/// 每朵云的图集 UV、亮度、仰角只在 Awake 生成一次，每帧只更新跟随相机的位置矩阵，
/// 因此不产生托管分配。绘制顺序按距相机由远到近，保证半透明叠加正确。
/// </para>
/// </summary>
public class CloudBillboardField : MonoBehaviour
{
    [Header("贴片云")]
    [InspectorName("启用贴片云")] [SerializeField] private bool _enableBillboardClouds = false;
    [InspectorName("云朵材质")] [SerializeField] private Material _cloudMaterial;
    [InspectorName("云朵 Mesh(留空用内置 Quad)")] [SerializeField] private Mesh _quadMesh;
    [InspectorName("云朵数量")] [Range(1, 64)] [SerializeField] private int _cloudCount = 24;
    [InspectorName("分布半径(米)")] [Min(100f)] [SerializeField] private float _radius = 4000f;
    [InspectorName("仰角范围(度)")] [SerializeField] private Vector2 _elevationRange = new Vector2(2f, 14f);
    [InspectorName("尺寸范围(米)")] [SerializeField] private Vector2 _sizeRange = new Vector2(700f, 1600f);
    [InspectorName("图集格子(列,行)")] [SerializeField] private Vector2 _atlasCells = new Vector2(4f, 2f);
    [InspectorName("方位漂移(度/秒)")] [SerializeField] private float _driftSpeed = 0.8f;
    [InspectorName("随机种子")] [SerializeField] private int _seed = 20241207;
    [InspectorName("绘制层")] [SerializeField] private int _layer;

    [Header("光照与天气")]
    [InspectorName("太阳光")] [SerializeField] private Light _sunLight;
    [InspectorName("月亮光")] [SerializeField] private Light _moonLight;
    [InspectorName("联动天气与雾色")] [SerializeField] private bool _useWeatherLink = true;

    private static readonly int CloudUvRectId = Shader.PropertyToID("_CloudUvRect");
    private static readonly int CloudTintId = Shader.PropertyToID("_CloudTint");
    private static readonly int CloudElevationId = Shader.PropertyToID("_CloudElevation");
    private static readonly int BillboardSunDirId = Shader.PropertyToID("_BillboardSunDir");
    private static readonly int BillboardSunColorId = Shader.PropertyToID("_BillboardSunColor");
    private static readonly int BillboardHazeColorId = Shader.PropertyToID("_BillboardHazeColor");
    private static readonly int BillboardLerpId = Shader.PropertyToID("_BillboardLerp");
    private static readonly int BillboardExposureId = Shader.PropertyToID("_BillboardExposure");

    private float[] _azimuths;
    private float[] _elevations;
    private float[] _sizes;
    private float[] _flips;
    private float[] _depths;
    private Matrix4x4[] _matrices;
    private MaterialPropertyBlock[] _blocks;
    private int[] _order;
    private Camera _mainCamera;

    private void Awake()
    {
        if (_quadMesh == null)
            _quadMesh = Resources.GetBuiltinResource<Mesh>("Quad.fbx");
        _mainCamera = Camera.main;
        BuildClouds();
    }

    private void Update()
    {
        if (!_enableBillboardClouds || _cloudMaterial == null || _quadMesh == null)
            return;

        int count = Mathf.Clamp(_cloudCount, 1, 64);
        if (_matrices == null || _matrices.Length != count)
            BuildClouds();

        if (_mainCamera == null) _mainCamera = Camera.main;
        Camera camera = _mainCamera;
        if (camera == null)
            return;

        RefreshEnvironment();

        Vector3 cameraPosition = camera.transform.position;
        Quaternion billboardRotation = camera.transform.rotation;
        float drift = _driftSpeed * Time.deltaTime;

        for (int i = 0; i < _matrices.Length; i++)
        {
            _azimuths[i] = Mathf.Repeat(_azimuths[i] + drift, 360f);
            float azimuth = _azimuths[i] * Mathf.Deg2Rad;
            float elevation = _elevations[i] * Mathf.Deg2Rad;
            float cosElevation = Mathf.Cos(elevation);
            Vector3 dir = new Vector3(
                Mathf.Sin(azimuth) * cosElevation,
                Mathf.Sin(elevation),
                Mathf.Cos(azimuth) * cosElevation);
            Vector3 center = cameraPosition + dir * _radius;
            Vector3 scale = new Vector3(_sizes[i] * _flips[i], _sizes[i], _sizes[i]);
            _matrices[i] = Matrix4x4.TRS(center, billboardRotation, scale);
            _depths[i] = _radius * _radius;
        }

        SortByDepthDescending();

        for (int i = 0; i < _order.Length; i++)
        {
            int index = _order[i];
            Graphics.DrawMesh(_quadMesh, _matrices[index], _cloudMaterial, _layer, camera, 0, _blocks[index], false, false, false);
        }
    }

    /// <summary>按种子生成每朵云固定的方位/仰角/尺寸/图集格子/亮度</summary>
    private void BuildClouds()
    {
        int count = Mathf.Clamp(_cloudCount, 1, 64);
        _azimuths = new float[count];
        _elevations = new float[count];
        _sizes = new float[count];
        _flips = new float[count];
        _depths = new float[count];
        _matrices = new Matrix4x4[count];
        _blocks = new MaterialPropertyBlock[count];
        _order = new int[count];

        int columns = Mathf.Max(1, Mathf.RoundToInt(_atlasCells.x));
        int rows = Mathf.Max(1, Mathf.RoundToInt(_atlasCells.y));
        System.Random random = new System.Random(_seed);

        for (int i = 0; i < count; i++)
        {
            _azimuths[i] = (float)random.NextDouble() * 360f;
            _elevations[i] = Mathf.Lerp(_elevationRange.x, _elevationRange.y, (float)random.NextDouble());
            _sizes[i] = Mathf.Lerp(_sizeRange.x, _sizeRange.y, (float)random.NextDouble());
            _flips[i] = random.Next(2) == 0 ? 1f : -1f;
            _order[i] = i;
            _matrices[i] = Matrix4x4.identity;

            int cellX = random.Next(columns);
            int cellY = random.Next(rows);
            Vector4 uvRect = new Vector4((float)cellX / columns, (float)cellY / rows, 1f / columns, 1f / rows);
            float brightness = Mathf.Lerp(0.85f, 1.1f, (float)random.NextDouble());

            MaterialPropertyBlock block = new MaterialPropertyBlock();
            block.SetVector(CloudUvRectId, uvRect);
            block.SetVector(CloudTintId, new Vector4(brightness, brightness, brightness, 1f));
            block.SetFloat(CloudElevationId, _elevations[i]);
            _blocks[i] = block;
        }
    }

    /// <summary>每帧刷新一次共用的光照/雾色参数（所有云朵共享，故用全局变量）</summary>
    private void RefreshEnvironment()
    {
        Light light = PickMainLight();
        Vector3 sunDirection = light != null ? -light.transform.forward : Vector3.up;
        Color sunColor = light != null ? NormalizeColor(light.color) : Color.white;

        Vector3 dayRef = _sunLight != null ? -_sunLight.transform.forward : sunDirection;
        float dayLerp = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(-0.1f, 0.3f, dayRef.y));
        float exposure = _useWeatherLink ? WeatherAtmosphereController.CloudBrightnessMultiplier : 1f;
        Color hazeColor = _useWeatherLink
            ? WeatherAtmosphereController.FogColor
            : new Color(0.72f, 0.78f, 0.86f, 1f);

        Shader.SetGlobalVector(BillboardSunDirId, sunDirection);
        Shader.SetGlobalColor(BillboardSunColorId, sunColor);
        Shader.SetGlobalColor(BillboardHazeColorId, hazeColor);
        Shader.SetGlobalFloat(BillboardLerpId, dayLerp);
        Shader.SetGlobalFloat(BillboardExposureId, exposure);
    }

    /// <summary>取当前主光源：太阳优先，太阳落下时用月亮（与主云层同一规则）</summary>
    private Light PickMainLight()
    {
        bool sunOn = _sunLight != null && _sunLight.intensity > 0.01f;
        bool moonOn = _moonLight != null && _moonLight.intensity > 0.01f;
        if (sunOn && moonOn)
            return _sunLight.intensity >= _moonLight.intensity ? _sunLight : _moonLight;
        if (sunOn) return _sunLight;
        if (moonOn) return _moonLight;
        return null;
    }

    /// <summary>按最大通道归一化颜色：保留色相，把亮度拉到 1（全黑时返回白色）</summary>
    private static Color NormalizeColor(Color c)
    {
        float max = Mathf.Max(c.r, Mathf.Max(c.g, c.b));
        if (max < 0.001f)
            return Color.white;
        return new Color(c.r / max, c.g / max, c.b / max, 1f);
    }

    /// <summary>按距相机由远到近排序，半透明叠加需要远先画</summary>
    private void SortByDepthDescending()
    {
        for (int i = 1; i < _order.Length; i++)
        {
            int current = _order[i];
            float depth = _depths[current];
            int j = i - 1;
            while (j >= 0 && _depths[_order[j]] < depth)
            {
                _order[j + 1] = _order[j];
                j--;
            }
            _order[j + 1] = current;
        }
    }

    private void OnValidate()
    {
        _cloudCount = Mathf.Clamp(_cloudCount, 1, 64);
        _radius = Mathf.Max(_radius, 100f);
        if (_elevationRange.y < _elevationRange.x) _elevationRange.y = _elevationRange.x;
        if (_sizeRange.y < _sizeRange.x) _sizeRange.y = _sizeRange.x;
        _atlasCells.x = Mathf.Max(_atlasCells.x, 1f);
        _atlasCells.y = Mathf.Max(_atlasCells.y, 1f);
    }

    private void OnDestroy()
    {
        _blocks = null;
        _matrices = null;
    }
}
}
