using FPSGame.Core;
using FPSGame.GameContract;
using UnityEngine;
using FPSGame.Audio;
namespace FPSGame.AI
{
    /// <summary>
    /// 有这个的单位可以拉烟
    /// </summary>
    [AddComponentMenu("单位/_技能/拉烟", 30)]
    public class UnitSkill_CallReinforcement : UnitSkill_Base
    {
        public Transform point;
        public AudioClip cilp;
        public GameObject ps;

        protected override void SkillStart() 
        { 
         
        }
        protected override void SkillEnd()
        {
            Vector3 pos = point != null ? point.position : m_Controller.CenterPos;
            Quaternion roat = point != null ? point.rotation : Quaternion.identity;
            if (BattleHub.Current.CreatWave(WaveCreateParams.Default.Set(pos)))
            {
                _ = AudioSvc.PlaySound(new(cilp, pos, 100, AudioGroups.Enemy, 1));
                VfxPool.Creat(ps, pos, roat);
            }
        }



    }

}