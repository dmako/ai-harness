using Avalonia;
using Harness.Ui.ViewModels;

namespace Harness.Ui.Controls;

/// <summary>
/// The UI's motion (style.css's transitions and animations): Styles/Motion.axaml on the main view, and the switch the
/// code-driven motion asks. All of it is left out when the user asked for reduced motion, as prefers-reduced-motion
/// did in the JavaScript UI.
/// </summary>
public static class Motion
{
    /// <summary>Whether <paramref name="host"/> allows motion: unless its user asked for less (unknown allows it).</summary>
    public static bool Allowed(UiHostContext? host) => host?.ReducedMotion?.Invoke() is not true;

    /// <summary>Adds the motion styles to <paramref name="target"/>, or takes them away, as <paramref name="allowed"/> says.</summary>
    public static void Apply(StyledElement target, bool allowed)
    {
        ArgumentNullException.ThrowIfNull(target);
        var present = target.Styles.OfType<Styles.MotionStyles>().FirstOrDefault();
        if (allowed && present is null)
        {
            target.Styles.Add(new Styles.MotionStyles());
        }
        else if (!allowed && present is not null)
        {
            target.Styles.Remove(present);
        }
    }

    /// <summary>Whether <paramref name="target"/> has the motion styles.</summary>
    public static bool IsApplied(StyledElement target) =>
        target?.Styles.OfType<Styles.MotionStyles>().Any() is true;

    /// <summary>Whether motion is on for <paramref name="element"/>: the motion styles are on it or an ancestor.</summary>
    public static bool IsOn(StyledElement? element)
    {
        for (var at = element; at is not null; at = at.Parent as StyledElement)
        {
            if (IsApplied(at))
            {
                return true;
            }
        }
        return false;
    }
}
