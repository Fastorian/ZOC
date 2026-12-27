using System;
using System.Windows;

namespace Zoc.App.Services;

/// <summary>
/// Глобальный переключатель анимаций. Учитывает настройку «Уменьшить анимации»
/// и системный параметр Windows «Показывать анимации в Windows».
/// </summary>
public static class UiAnimationSettings
{
    public static bool ReduceAnimations { get; private set; }

    public static event Action? Changed;

    public static void Apply(bool reduce)
    {
        var effective = reduce || !SystemParameters.ClientAreaAnimation;
        if (ReduceAnimations == effective)
        {
            return;
        }

        ReduceAnimations = effective;
        Changed?.Invoke();
    }
}
