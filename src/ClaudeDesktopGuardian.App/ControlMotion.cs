using System.Windows;
using System.Windows.Media;

namespace ClaudeDesktopGuardian.App;

public sealed class ControlMotion : VisualStateManager
{
    public static bool Enabled => SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;

    protected override bool GoToStateCore(FrameworkElement control, FrameworkElement stateGroupsRoot, string stateName,
        VisualStateGroup group, VisualState state, bool useTransitions) =>
        state is not null && group is not null &&
        base.GoToStateCore(control, stateGroupsRoot, stateName, group, state, useTransitions && Enabled);
}

public static class ButtonVisuals
{
    public static readonly DependencyProperty IconProperty =
        DependencyProperty.RegisterAttached("Icon", typeof(Geometry), typeof(ButtonVisuals));

    public static readonly DependencyProperty IsBusyProperty =
        DependencyProperty.RegisterAttached("IsBusy", typeof(bool), typeof(ButtonVisuals));

    public static Geometry? GetIcon(DependencyObject target) => (Geometry?)target.GetValue(IconProperty);
    public static void SetIcon(DependencyObject target, Geometry? value) => target.SetValue(IconProperty, value);
    public static bool GetIsBusy(DependencyObject target) => (bool)target.GetValue(IsBusyProperty);
    public static void SetIsBusy(DependencyObject target, bool value) => target.SetValue(IsBusyProperty, value);
}
