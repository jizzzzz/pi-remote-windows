// Checks KeyMap.ToEvdev for every key, as the low-level keyboard hook reports it (vk, scan code, LLKHF_EXTENDED),
// against the Linux evdev code the Pi must receive. Then sweeps every VK of the current Windows layout and lists
// any key that would be dropped. Build and run: build.ps1 -Keys
using System;
using System.Runtime.InteropServices;
using PiLink;

static class KeysTest
{
    [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint type);

    static int fails, passes;

    static void K(string name, uint vk, uint sc, bool ext, int want)
    {
        int got = KeyMap.ToEvdev(vk, sc, ext);
        if (got == want) passes++;
        else { fails++; Console.WriteLine("FAIL {0,-22} vk {1:X2} sc {2}{3:X2}  want {4}  got {5}", name, vk, ext ? "E0 " : "", sc, want, got); }
    }

    static int Main()
    {
        K("Esc", 0x1B, 0x01, false, 1);
        string row1 = "1234567890";
        for (int i = 0; i < 10; i++) K(row1[i].ToString(), row1[i], (uint)(0x02 + i), false, 2 + i);
        K("Minus", 0xBD, 0x0C, false, 12); K("Equal", 0xBB, 0x0D, false, 13); K("Backspace", 0x08, 0x0E, false, 14);
        K("Tab", 0x09, 0x0F, false, 15);
        string q = "QWERTYUIOP"; for (int i = 0; i < 10; i++) K(q[i].ToString(), q[i], (uint)(0x10 + i), false, 16 + i);
        K("[", 0xDB, 0x1A, false, 26); K("]", 0xDD, 0x1B, false, 27); K("Enter", 0x0D, 0x1C, false, 28);
        K("Left Ctrl", 0xA2, 0x1D, false, 29);
        string a = "ASDFGHJKL"; for (int i = 0; i < 9; i++) K(a[i].ToString(), a[i], (uint)(0x1E + i), false, 30 + i);
        K(";", 0xBA, 0x27, false, 39); K("'", 0xDE, 0x28, false, 40); K("`", 0xC0, 0x29, false, 41);
        K("Left Shift", 0xA0, 0x2A, false, 42); K("\\", 0xDC, 0x2B, false, 43);
        string z = "ZXCVBNM"; for (int i = 0; i < 7; i++) K(z[i].ToString(), z[i], (uint)(0x2C + i), false, 44 + i);
        K(",", 0xBC, 0x33, false, 51); K(".", 0xBE, 0x34, false, 52); K("/", 0xBF, 0x35, false, 53);
        K("Right Shift (hook: E0)", 0xA1, 0x36, true, 54);
        K("Right Shift (plain)", 0xA1, 0x36, false, 54);
        K("KP *", 0x6A, 0x37, false, 55); K("Left Alt", 0xA4, 0x38, false, 56); K("Space", 0x20, 0x39, false, 57);
        K("Caps Lock", 0x14, 0x3A, false, 58);
        for (int i = 0; i < 10; i++) K("F" + (i + 1), (uint)(0x70 + i), (uint)(0x3B + i), false, 59 + i);
        K("Num Lock", 0x90, 0x45, true, 69); K("Scroll Lock", 0x91, 0x46, false, 70);
        uint[] kpVk = { 0x67, 0x68, 0x69, 0x6D, 0x64, 0x65, 0x66, 0x6B, 0x61, 0x62, 0x63, 0x60, 0x6E };
        for (int i = 0; i < kpVk.Length; i++) K("Keypad sc " + (0x47 + i).ToString("X2"), kpVk[i], (uint)(0x47 + i), false, 71 + i);
        K("Keypad 7 (NumLock off)", 0x24, 0x47, false, 71);
        K("ISO \\ (102nd)", 0xE2, 0x56, false, 86); K("F11", 0x7A, 0x57, false, 87); K("F12", 0x7B, 0x58, false, 88);
        for (int i = 0; i < 11; i++) K("F" + (13 + i), (uint)(0x7C + i), (uint)(0x64 + i), false, 183 + i);
        K("F24", 0x87, 0x76, false, 194);
        K("KP Enter", 0x0D, 0x1C, true, 96); K("Right Ctrl", 0xA3, 0x1D, true, 97); K("KP /", 0x6F, 0x35, true, 98);
        K("Print Screen", 0x2C, 0x37, true, 99); K("Alt+PrintScreen", 0x2C, 0x54, false, 99);
        K("Right Alt / AltGr", 0xA5, 0x38, true, 100);
        K("Home", 0x24, 0x47, true, 102); K("Up", 0x26, 0x48, true, 103); K("Page Up", 0x21, 0x49, true, 104);
        K("Left", 0x25, 0x4B, true, 105); K("Right", 0x27, 0x4D, true, 106); K("End", 0x23, 0x4F, true, 107);
        K("Down", 0x28, 0x50, true, 108); K("Page Down", 0x22, 0x51, true, 109); K("Insert", 0x2D, 0x52, true, 110);
        K("Delete", 0x2E, 0x53, true, 111);
        K("Left Win", 0x5B, 0x5B, true, 125); K("Right Win", 0x5C, 0x5C, true, 126); K("Menu", 0x5D, 0x5D, true, 127);
        K("Pause", 0x13, 0x45, false, 119); K("Ctrl+Break", 0x03, 0x46, true, 119);
        K("Mute", 0xAD, 0x20, true, 113); K("Volume Down", 0xAE, 0x2E, true, 114); K("Volume Up", 0xAF, 0x30, true, 115);
        K("Play/Pause", 0xB3, 0x22, true, 164); K("Stop", 0xB2, 0x24, true, 166);
        K("Previous", 0xB1, 0x10, true, 165); K("Next", 0xB0, 0x19, true, 163);
        K("KP =", 0x92, 0x59, false, 117); K("Yen", 0xDC, 0x7D, false, 124); K("Help", 0x2F, 0x63, false, 138);
        K("Browser Back", 0xA6, 0x6A, true, 158); K("Browser Forward", 0xA7, 0x69, true, 159);
        K("Browser Refresh", 0xA8, 0x67, true, 173); K("Browser Stop", 0xA9, 0x68, true, 128);
        K("Browser Search", 0xAA, 0x65, true, 217); K("Browser Home", 0xAC, 0x32, true, 172);
        K("Mail", 0xB4, 0x6C, true, 155); K("Media Select", 0xB5, 0x6D, true, 226);
        K("My Computer", 0xB6, 0x6B, true, 157); K("Calculator", 0xB7, 0x21, true, 140);
        K("Sleep (kept off the Pi)", 0x5F, 0x5F, true, 0);
        // must be dropped: fake keys Windows makes up
        K("fake LCtrl (AltGr)", 0xA2, 0x21D, false, 0);
        K("fake LShift (E0 2A)", 0xA0, 0x2A, true, 0);

        Console.WriteLine("table: {0} ok, {1} failed", passes, fails);

        // Sweep the current layout: every VK that has a scan code must map to some evdev key.
        int dropped = 0;
        for (uint vk = 1; vk < 0xFF; vk++)
        {
            if (vk == 0x10 || vk == 0x11 || vk == 0x12) continue;   // generic Shift/Ctrl/Alt: hook reports L/R VKs
            uint sx = MapVirtualKey(vk, 4 /* MAPVK_VK_TO_VSC_EX */);
            if (sx == 0) continue;
            bool ext = (sx & 0xFF00) == 0xE000;
            if ((sx & 0xFF00) == 0xE100) continue;                    // Pause: checked above by VK
            if (KeyMap.ToEvdev(vk, sx & 0xFF, ext) == 0) { dropped++; Console.WriteLine("layout: vk {0:X2} sc {1:X4} has no evdev code", vk, sx); }
        }
        Console.WriteLine("layout sweep: {0} keys without a mapping", dropped);
        return fails == 0 ? 0 : 1;
    }
}
