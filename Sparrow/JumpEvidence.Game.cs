#if JOURNAL
using System;
using System.Runtime.InteropServices;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.Input;
using FFXIVClientStructs.FFXIV.Client.UI;
using Framework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

internal static unsafe class JumpObservation
{
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);

    internal static JumpEvidence.Result Sample(ref JumpEvidence evidence, UIInputData* input, IGamepadState? pad = null)
    {
        try
        {
            var game = Framework.Instance();
            if (input == null || input->Keybinds == null || game == null || game->WindowInactive ||
                game->GameWindow == null || game->GameWindow->WindowHandle == 0 ||
                game->GameWindow->WindowHandle != GetForegroundWindow() ||
                InputData.MemberFunctionPointers.GetKeybind == null ||
                InputData.MemberFunctionPointers.IsInputIdDown == null)
            {
                evidence.Block();
                return JumpEvidence.Result.None;
            }
            var binding = input->GetKeybind(InputId.JUMP);
            if (binding == null) { evidence.Block(); return JumpEvidence.Result.None; }
            bool action = input->IsInputIdDown(InputId.JUMP) ||
                InputData.MemberFunctionPointers.IsInputIdPressed != null && input->IsInputIdPressed(InputId.JUMP);
            int bound = 0, device = 0, slot = 0;
            const KeyStateFlags active = KeyStateFlags.Down | KeyStateFlags.Pressed | KeyStateFlags.Held;
            foreach (var control in binding->KeySettings)
            {
                int mask = 1 << slot++, code = (int)control.Key;
                if (code <= 0 || code >= (int)SeVirtualKey.PAD_LMB || code >= input->KeyboardInputs.KeyState.Length) continue;
                if (control.KeyModifier == input->CurrentKeyModifier && (input->KeyboardInputs.KeyState[code] & active) != 0)
                    bound |= mask;
                if (GetAsyncKeyState(code) < 0 && Modifiers(control.KeyModifier)) device |= mask;
            }
            // API 15 maps PAD_UP through PAD_Start to the sixteen corresponding
            // button bits. An axis, UI-only pulse or unrelated button never qualifies.
            slot = 2;
            foreach (var control in binding->GamepadSettings)
            {
                int mask = 1 << slot++, bit = (int)control.Key - (int)SeVirtualKey.PAD_UP;
                if ((uint)bit >= 16 || control.GamepadModifier != input->CurrentGamepadModifier) continue;
                var button = (GamepadButtonsFlags)(1 << bit);
                if (((input->GamepadInputs.Buttons | input->GamepadInputs.ButtonsPressed) & button) != 0)
                    bound |= mask;
                bool raw = pad != null ? !pad.EnableGamepadNav &&
                    pad.Raw((Dalamud.Game.ClientState.GamePad.GamepadButtons)button) > 0 :
                    ((game->GamepadInputs.Buttons | game->GamepadInputs.ButtonsPressed) & button) != 0;
                if (raw) device |= mask;
            }
            return evidence.Read(Environment.TickCount64, action, bound, device);
        }
        catch
        {
            evidence.Block();
            return JumpEvidence.Result.None;
        }
    }

    private static bool Modifiers(KeyModifierFlag modifiers) =>
        ((modifiers & KeyModifierFlag.Ctrl) == 0 || GetAsyncKeyState(0x11) < 0) &&
        ((modifiers & KeyModifierFlag.Shift) == 0 || GetAsyncKeyState(0x10) < 0) &&
        ((modifiers & KeyModifierFlag.Alt) == 0 || GetAsyncKeyState(0x12) < 0);
}
#endif
