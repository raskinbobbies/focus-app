namespace FocusApp;

/// When a Settings page's closed "More" section opens by itself (settings revamp PR 2, owner 2026-12-03): hiding a
/// setting must never hide something that needs the owner's attention. Pure, so it's tested without WPF.
static class SettingsMore
{
    /// Apps & windows → More holds the admin helper and the hidden admin windows. It opens when the helper needs an
    /// update or has a problem (Mismatch, Unsafe, NoPin), or an earlier session left admin windows hidden.
    public static bool AppsOpensItself(bool helperNeedsAttention, int hiddenAdminWindows) => helperNeedsAttention || hiddenAdminWindows > 0;
}
