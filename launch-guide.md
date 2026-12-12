# Codex Control Center: companion shortcut

This is a local release candidate, not the public `v1.0.0` release. The companion shortcut opens the installed Microsoft Store Codex through a running Control Center instance. It does not replace the original `Codex.lnk`, patch the Store package, or intercept the Start menu.

## Safe setup

1. Use an independent terminal to confirm that the Store Codex window is idle, has no active turn or Goal, and is not already owned by another Control Center instance.
2. Extract this package to a dedicated directory. Use an existing Control Center settings directory containing its `settings.json`; do not point the shortcut at a new empty store unless you intend to configure it separately.
3. Install the separate companion shortcut from the extracted directory:

   ```powershell
   .\Install-CodexMainShortcut.ps1 -ControlCenterExe (Join-Path $PWD 'CodexSwitchboard.exe') -ControlCenterHome '<existing settings directory>'
   ```

4. Open `Codex (CCC).lnk` only after the idle check. A second activation should foreground the existing managed primary window rather than create another Desktop or worker.

The candidate serializes primary Desktop ownership across Control Center instances and rechecks the native Store lock immediately before a managed launch. These guards do not replace the idle and ownership checks required before working with an existing user profile.

## Acceptance boundary

The original Store shortcut and Store package are left unchanged. Native Send, visible PNG selection and delivery, real-provider qualification, and the final public release remain separate acceptance steps unless the candidate evidence explicitly records them as passed.

## Rollback

After the managed session is idle, remove only `Codex (CCC).lnk`. Use the unchanged original `Codex.lnk` or the Start menu to return to the normal Store launch path.
