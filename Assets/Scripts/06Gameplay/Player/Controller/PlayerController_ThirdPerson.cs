using FPSGame.GameContract;
using FPSGame.Game;

using UnityEngine;
using FPSGame.AI;

namespace FPSGame.Gameplay
{

    /// <summary>
    /// PlayerController 第三人称视角相关逻辑
    /// </summary>
    public partial class PlayerController
    {
        private Vector3 _thirdPersonCameraVelocity;

        private Transform _cameraOriginalParent;

        /// <summary>第三人称相机视距缩放系数，1 = 正常距离，0.5 = 视距缩小一半</summary>
        private float _thirdPersonDistanceScale = 1f;

        public Vector3 ScreenCenterTargetPoint { get; private set; }

        /// <summary>
        /// 第三人称相机视距缩放系数（1 = 正常，0.5 = 视距缩小一半）。
        /// 由外部按需设置，例如与物体交互时拉近镜头，让交互物看起来更大。
        /// </summary>
        public float ThirdPersonDistanceScale
        {
            get => _thirdPersonDistanceScale;
            set => _thirdPersonDistanceScale = Mathf.Clamp(value, 0.1f, 1f);
        }

        /// <summary>
        /// 第三人称旋转速度（限制上限，避免 angularSpeed 过大导致瞬间转向）
        /// </summary>
        private const float k_ThirdPersonRotationSpeedMax = 10f;

        /// <summary>
        /// 重置相机父级
        /// </summary>
        private void RestoreCameraParent()
        {
            if (_cameraOriginalParent && PlayerCamera && _cameraOriginalParent.gameObject.activeInHierarchy)
            {
                PlayerCamera.transform.SetParent(_cameraOriginalParent, true);
                _cameraOriginalParent = null;
            }
        }

        private void HandleToggleView()
        {
            if (!IsDead && InputHandler.GetToggleViewDown())
            {
                // 只翻转"偏好"：瞄准期间的临时翻转会让生效值反着来，按生效值翻会翻不动
                bool before = IsThirdPerson;
                _isThirdPerson = !_isThirdPerson;
                if (IsThirdPerson != before) ApplyViewMode();
            }
        }

        /// <summary>第三人称下按住右键期间点中键临时切的第一人称（生效状态，不是玩家的视角偏好）</summary>
        private bool _aimViewOverride;

        /// <summary>
        /// 是否正由"按住右键 + 点中键"临时停在第一人称。
        /// 武器层拿它当瞄准触发（不是放行 canAim）：能瞄准的枪切过去就进瞄准，不能瞄准的只切视角。
        /// </summary>
        public bool FirstPersonAimOverride => _aimViewOverride && _isThirdPerson;

        /// <summary>
        /// 第三人称下按住右键（瞄准键）时点中键 ⇒ 临时切第一人称（再点一次切回），松开右键 ⇒ 无条件还原。
        /// ⚠ 只改 IsThirdPerson 的**生效值**（见其 getter），偏好 _isThirdPerson 不动 ⇒ 松右键必定回第三人称。
        /// ⚠ 偏好本来就是第一人称时整条不响应（本热键只服务"第三人称时想临时看看第一人称"）。
        /// ⚠ 双持时也不生效：那时右键是副手开火口（见 PlayerWeaponsManager.UpdateFirstWeapon），
        ///   兼做视角键会边打边翻。
        /// </summary>
        private void HandleAimViewToggle()
        {
            bool aiming = !IsDead
                && _isThirdPerson
                && WeaponsManager.GetActiveSecWeapon() == null
                && InputHandler.GetAimInputHeld();

            if (!aiming)
            {
                SetAimViewOverride(false); // 松右键 / 死亡 / 双持 / 偏好非第三人称 ⇒ 立刻还原
            }
            else if (InputHandler.GetMiddleMouseDown())
            {
                SetAimViewOverride(!_aimViewOverride);
            }
        }

        private void SetAimViewOverride(bool value)
        {
            if (_aimViewOverride == value) return;
            _aimViewOverride = value;
            // 复用整套视角切换（剔除层/武器相机/相机父级/准星事件），不要在东家再各改一遍
            ApplyViewMode();
        }

        /// <summary>
        /// 第三人称角色旋转
        /// </summary>
        private void HandleRotationThirdPerson()
        {
            float dt = Time.deltaTime;
            float rawAngularSpeed = GetAttribute(UnitAttrType.AngularSpeed).FinalValue.RawFloat;

            m_CameraVerticalAngle += InputHandler.GetLookInputsVertical() * rawAngularSpeed * dt;
            // 存的角度也用第三人称那一套限位：否则鼠标能一直往累积到 89，切回第一人称会突然抬头
            // ⚠ 走带姿态收紧的取值（趴姿 25），别直接读 _thirdPersonUpperLimit，否则趴着还能抬 70 度
            m_CameraVerticalAngle = Mathf.Clamp(m_CameraVerticalAngle, -ThirdPersonPitchUpLimit, ThirdPersonPitchDownLimit);

            bool isAiming = WeaponsManager.IsAiming;

            // 瞄准状态变化时开关头部IK组件
            if (isAiming != _wasAimingLastFrame)
            {
                SetLookIK(isAiming);

            }
            _wasAimingLastFrame = isAiming;

            Vector3 rawInput = InputHandler.GetMoveInput();
            bool isMoving = rawInput.sqrMagnitude > 0.01f;

            if (isAiming)
            {
                // 瞄准时：_cameraYaw 由 HandleThirdPersonCamera 中鼠标输入驱动
                // 角色朝向瞄准方向
                float yawDelta = InputHandler.GetLookInputsHorizontal() * rawAngularSpeed * dt;
                _cameraYaw += yawDelta;
                Quaternion targetRotation = Quaternion.Euler(0, _cameraYaw, 0);
                transform.rotation = Quaternion.Slerp(transform.rotation, targetRotation, rawAngularSpeed * dt);
            }
            else
            {
                float angularSpeed = Mathf.Min(rawAngularSpeed, k_ThirdPersonRotationSpeedMax);
                if (isMoving)
                {
                    // 非瞄准 + 移动：面向移动方向（基于相机yaw）
                    float yawRad = _cameraYaw * Mathf.Deg2Rad;
                    Vector3 camForward = new Vector3(Mathf.Sin(yawRad), 0, Mathf.Cos(yawRad));
                    Vector3 camRight = new Vector3(Mathf.Cos(yawRad), 0, -Mathf.Sin(yawRad));
                    Vector3 moveDir = (camForward * rawInput.z + camRight * rawInput.x).normalized;
                    transform.rotation = Quaternion.Slerp(transform.rotation, Quaternion.LookRotation(moveDir), angularSpeed * dt);
                }
                else
                {
                    // 非瞄准 + 静止：快速转向相机方向
                    Quaternion targetRotation = Quaternion.Euler(0, _cameraYaw, 0);
                    transform.rotation = Quaternion.Slerp(transform.rotation, targetRotation, angularSpeed * dt);
                }
            }
        }

        /// <summary>
        /// 根据 IsThirdPerson 状态应用视角切换效果
        /// </summary>
        private void ApplyViewMode()
        {
            //第一人称和第三人称瞄准时使用IK
            if (IsThirdPerson)
            {
                PlayerCamera.cullingMask |= LayerDefinition.FirstPersonIgnoreLayers;
                WeaponsManager.WeaponCamera.enabled = false;
                SetLookIK(false);
            }
            else
            {
                PlayerCamera.cullingMask &= ~LayerDefinition.FirstPersonIgnoreLayers;
                WeaponsManager.WeaponCamera.enabled = true;
                RestoreCameraParent();
                SetLookIK(true);
            }

            GlobalEventBus.ViewSwitch(IsThirdPerson);

            // 趴姿的"藏 Body 网格"只对第一人称生效 ⇒ 切视角时立刻重新应用一次
            // （第三人称必须把 Body 还原出来，否则看不到自己的身体）；俯仰限位则按当前视角重新夹一次
            ApplyStanceBodyLayer();
            ClampPitchToStance();

            // 视角切换后刷新武器瞄准状态，确保准星等UI正确
            WeaponsManager.RefreshAimState();
            // 瞄准镜模型只在第一人称显示：切视角时 IsAiming 往往不变（不抛 OnAim）⇒ 必须在这里补一次
            WeaponsManager.RefreshScopeVisible();
        }


        /// <summary>
        /// 设置注视IK
        /// </summary>
        /// <param name="state"></param>
        private void SetLookIK(bool state)
        {
            lookAtCont.enabled = state;
            lookAtCont.ik.enabled = state;
        }


        private bool _wasAimingLastFrame;

        private RootMotion.FinalIK.AimIK _aimIK;
        private RootMotion.FinalIK.AimController _aimController;

        /// <summary>
        /// 第三人称移动输入：基于相机yaw
        /// </summary>
        private Vector3 GetInputMoveThirdPerson()
        {
            Vector3 rawInput = InputHandler.GetMoveInput();
            float yawRad = _cameraYaw * Mathf.Deg2Rad;
            Vector3 camForward = new Vector3(Mathf.Sin(yawRad), 0, Mathf.Cos(yawRad));
            Vector3 camRight = new Vector3(Mathf.Cos(yawRad), 0, -Mathf.Sin(yawRad));
            return camForward * rawInput.z + camRight * rawInput.x;
        }

        /// <summary>
        /// 第三人称相机处理
        /// </summary>
        private void HandleThirdPersonCamera()
        {
            if (!PlayerCamera || !_thirdPersonCameraPoint) return;

            bool isAiming = WeaponsManager.IsAiming;

            if (isAiming)
            {
                // 瞄准时：相机脱离父级，围绕 CenterPos 做轨道旋转
                if (PlayerCamera.transform.parent != null)
                {
                    _cameraOriginalParent = PlayerCamera.transform.parent;
                    PlayerCamera.transform.SetParent(null, true);
                }

                // 后坐力/屏震偏移叠加在限位之后：限位只约束"鼠标能抬多高"，不该把偏移切掉
                float clampedV = Mathf.Clamp(m_CameraVerticalAngle, -ThirdPersonPitchUpLimit, ThirdPersonPitchDownLimit)
                    + RecoilPitch + ShakePitch;

                Transform aimPoint = _thirdPersonAimCameraPoint ?? _thirdPersonCameraPoint;
                float xOffset = aimPoint.localPosition.x;
                float height = aimPoint.localPosition.y;
                float distance = Mathf.Abs(aimPoint.localPosition.z) * _thirdPersonDistanceScale;

                // ⚠ 偏移只加在相机上，_cameraYaw 本身不变 ⇒ 后坐力/屏震不会把移动方向也带偏
                Quaternion rotation = Quaternion.Euler(clampedV, _cameraYaw + RecoilYaw + ShakeYaw, CameraRoll);
                Vector3 offset = rotation * new Vector3(xOffset, height, -distance);
                Vector3 desiredPosition = StanceOrbitCenter + offset;

                // 遮挡检测
                Vector3 origin = StanceOrbitCenter;
                Vector3 dir = (desiredPosition - origin).normalized;
                float maxDist = Vector3.Distance(origin, desiredPosition);
                if (Physics.Raycast(origin, dir, out RaycastHit hit, maxDist, _thirdPersonOcclusionLayers, QueryTriggerInteraction.Ignore))
                {
                    float occludedDist = Mathf.Max(hit.distance - 0.3f, _thirdPersonMinDistance);
                    desiredPosition = origin + dir * occludedDist;
                }

                PlayerCamera.transform.position = Vector3.SmoothDamp(
                    PlayerCamera.transform.position, desiredPosition, ref _thirdPersonCameraVelocity, 1f / _thirdPersonSmoothSpeed);

                PlayerCamera.transform.rotation = Quaternion.Slerp(
                    PlayerCamera.transform.rotation, rotation, Time.deltaTime * _thirdPersonSmoothSpeed);
            }
            else
            {
                // 非瞄准：相机脱离父级，围绕角色旋转
                if (PlayerCamera.transform.parent != null)
                {
                    _cameraOriginalParent = PlayerCamera.transform.parent;
                    PlayerCamera.transform.SetParent(null, true);
                }

                float angularSpeed = GetAttribute(UnitAttrType.AngularSpeed).FinalValue.RawFloat * _thirdPersonRotationSensitivity;
                _cameraYaw += InputHandler.GetLookInputsHorizontal() * angularSpeed * Time.deltaTime;

                float clampedVertical = Mathf.Clamp(m_CameraVerticalAngle, -ThirdPersonPitchUpLimit, ThirdPersonPitchDownLimit)
                    + RecoilPitch + ShakePitch;

                // 相机位置：基于 _thirdPersonCameraPoint 的偏移
                float xOffset = _thirdPersonCameraPoint.localPosition.x;
                float height = _thirdPersonCameraPoint.localPosition.y;
                float distance = Mathf.Abs(_thirdPersonCameraPoint.localPosition.z) * _thirdPersonDistanceScale;

                Quaternion rotation = Quaternion.Euler(clampedVertical, _cameraYaw + RecoilYaw + ShakeYaw, CameraRoll);
                Vector3 offset = rotation * new Vector3(xOffset, height, -distance);

                Vector3 desiredPosition = StanceOrbitCenter + offset;

                // 遮挡检测
                Vector3 origin = StanceOrbitCenter;
                Vector3 dir = (desiredPosition - origin).normalized;
                float maxDist = Vector3.Distance(origin, desiredPosition);
                if (Physics.Raycast(origin, dir, out RaycastHit hit, maxDist, _thirdPersonOcclusionLayers, QueryTriggerInteraction.Ignore))
                {
                    float occludedDist = Mathf.Max(hit.distance - 0.3f, _thirdPersonMinDistance);
                    desiredPosition = origin + dir * occludedDist;
                }

                PlayerCamera.transform.position = Vector3.SmoothDamp(
                    PlayerCamera.transform.position, desiredPosition, ref _thirdPersonCameraVelocity, 1f / _thirdPersonSmoothSpeed);

                // 相机注视角色中心
                PlayerCamera.transform.rotation = Quaternion.Slerp(
                    PlayerCamera.transform.rotation, rotation, Time.deltaTime * _thirdPersonSmoothSpeed);
            }

            // 屏幕中心目标点
            var screenCenterRay = PlayerCamera.ViewportPointToRay(new Vector3(0.5f, 0.5f, 0));
            if (Physics.Raycast(screenCenterRay, out RaycastHit targetHit, 1000f, _thirdPersonOcclusionLayers, QueryTriggerInteraction.Ignore))
                ScreenCenterTargetPoint = targetHit.point;
            else
                ScreenCenterTargetPoint = screenCenterRay.GetPoint(500f);

            _wasAimingLastFrameCamera = isAiming;
        }

        private float _cameraYaw;
        private bool _wasAimingLastFrameCamera;
    }
}
