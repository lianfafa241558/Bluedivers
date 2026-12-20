using UnityEngine;

namespace FPSGame.AI
{
    /// <summary>
    /// 每帧把本物体（通常是另一个 ParticleSystem）摆到目标粒子系统指定粒子的世界位置上。
    /// <para>粒子系统之间没有“父粒子位置绑定”选项，需要这样读粒子位置来跟随。</para>
    /// </summary>
    [ExecuteAlways]
    [AddComponentMenu("特效/粒子跟随", 80)]
    public class ParticleFollower : MonoBehaviour
    {
        [InspectorName("目标粒子系统")]
        [Tooltip("要跟随哪个粒子系统里的粒子")]
        [SerializeField]
        private ParticleSystem _target;

        [InspectorName("跟随第几个粒子")]
        [Tooltip("目标同时有多个存活粒子时跟哪一个（0 = 第一个，越界取最后一个）")]
        [SerializeField]
        private int _particleIndex;

        [InspectorName("世界偏移")]
        [SerializeField]
        private Vector3 _offset;

        /// <summary>GetParticles 复用缓冲，避免每帧分配</summary>
        private ParticleSystem.Particle[] _buffer = new ParticleSystem.Particle[16];

        // 放在 LateUpdate：此时主粒子系统本帧模拟已完成，位置是最新的
        private void LateUpdate()
        {
            if (!_target) return;

            int count = _target.particleCount;
            if (count == 0) return;
            if (count > _buffer.Length) _buffer = new ParticleSystem.Particle[count];

            int read = _target.GetParticles(_buffer);
            if (read == 0) return;

            int index = Mathf.Clamp(_particleIndex, 0, read - 1);
            Vector3 pos = _buffer[index].position;
            // Local 模拟空间下粒子坐标是相对目标 Transform 的；World 下本身就是世界坐标
            if (_target.main.simulationSpace != ParticleSystemSimulationSpace.World)
            {
                pos = _target.transform.TransformPoint(pos);
            }
            transform.position = pos + _offset;
        }
    }
}
