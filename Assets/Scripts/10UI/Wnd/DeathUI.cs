using System.Collections;
using System.Collections.Generic;
using FPSGame.GameContract;
using UnityEngine;
using FPSGame.Game;

namespace FPSGame.UI
{
using FPSGame.Core;
using FPSGame.Gameplay;
using static FPSGame.WndTools.WndRootTool;
using FPSGame.Managers;

/// <summary>
/// 死亡与团灭判负界面。
/// </summary>
[AddComponentMenu("UI/窗口/死亡界面")]
public class DeathUI : Window
{


    private float time;
    /// <summary>是否处于团灭判负倒计时中</summary>
    private bool _countingDown;

    protected override void FirstShowWnd()
    {

    }
    public void Init()
    {
        UnitEventBus.OnPlayerDead += OnPlayerDead;
        UnitEventBus.OnPlayerRevive += OnPlayerRevive;
        BattleEventBus.OnWipeFailCountdown += OnWipeFailCountdown;
        BattleEventBus.OnWipeFailCancel += OnWipeFailCancel;
        SetWndState(false);
    }

    public override void OnDestroy()
    {
        base.OnDestroy();
        UnitEventBus.OnPlayerDead -= OnPlayerDead;
        UnitEventBus.OnPlayerRevive -= OnPlayerRevive;
        BattleEventBus.OnWipeFailCountdown -= OnWipeFailCountdown;
        BattleEventBus.OnWipeFailCancel -= OnWipeFailCancel;
    }

    protected override void ShowWnd()
    {

    }
    protected override void HideWnd()
    {
        StopCountdown();
    }


    void OnPlayerDead(IActor _)
    {
        SetWndState(true);
    }
    void OnPlayerRevive(IActor _)
    {
        SetWndState(false);
    }



    /// <summary>团灭判负倒计时：显示界面并按剩余秒数刷新文本</summary>
    void OnWipeFailCountdown(float remaining)
    {
        time = remaining;
        // 每轮团灭只启动一次：重复 StartDown 会复位窗口进出场状态并重播进入动画
        if (!_countingDown)
        {
            _countingDown = true;
            // 倒计时窗只在读数"变化"时刷新 ⇒ 取消后必须让它读到 0，否则读数冻在正数上，窗口永不收起
            WndManager.Instance.CreatCountDown(() => _countingDown ? (int)time : 0, CountDownTypeEnum.Red, 11);
        }
        SetWndState(true);
    }
    private void Update()
    {
        if (!_countingDown) return;
        if (time > 0)
        {
            time -= Time.deltaTime;
            return;
        }
        // 归零：倒计时窗读到 0 后自行收起；这里只复位状态，便于下一轮团灭重新启动
        _countingDown = false;
    }

    /// <summary>倒计时取消：被救起或判负条件不再满足</summary>
    void OnWipeFailCancel()
    {
        StopCountdown();
        // 仍有人处于死亡状态则保留界面，无人死亡则关闭
        if (BattleManager.Instance && !BattleManager.Instance.IsTeamWiped) SetWndState(false);
    }

    /// <summary>结束倒计时显示（读数由 provider 返回 0 驱动倒计时窗收起）</summary>
    private void StopCountdown()
    {
        _countingDown = false;
    }


}
}
