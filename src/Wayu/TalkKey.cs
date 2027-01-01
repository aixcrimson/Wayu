using System.Runtime.InteropServices;

namespace Wayu;

internal sealed record TalkKey(int Code, string Label)
{
    public const int Mouse4 = 0x05; // VK_XBUTTON1
    public const int Mouse5 = 0x06; // VK_XBUTTON2
    public static bool IsSideButton(int key) => key is Mouse4 or Mouse5;
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    public static bool Held(int key) => key != 0 && (GetAsyncKeyState(key) & 0x8000) != 0;
    public static bool Valid(int key) => key != 0 && Choices.Any(k => k.Code == key);
#if !WAYU_AUDIO_HOST
    public static bool CanDictate(Options config) => Valid(config.DictationKey);
#endif
    public string ShortLabel => Code switch { Mouse4 => "Mouse4", Mouse5 => "Mouse5", _ => Label };
    public static readonly TalkKey[] Choices = [
        new(0, "未设置"), new(Mouse4, "Mouse4 · 鼠标侧键 1"), new(Mouse5, "Mouse5 · 鼠标侧键 2"), new(4, "鼠标中键"),
        .. Enumerable.Range('A', 26).Select(c => new TalkKey(c, ((char)c).ToString())),
        .. Enumerable.Range(1, 12).Select(i => new TalkKey(0x6F + i, $"F{i}")),
        new(0xA2, "左 Ctrl"), new(0xA3, "右 Ctrl"), new(0xA4, "左 Alt"), new(0xA5, "右 Alt"),
        new(0x14, "Caps Lock"), new(0xC0, "反引号"), new(0x20, "空格")
    ];
    public static readonly TalkKey[] PttChoices = [.. Choices.Where(k => k.Code is not (0 or 4 or Mouse4 or Mouse5))];
    internal static bool ValidPtt(int key) => PttChoices.Any(k => k.Code == key);
    public static readonly TalkKey[] CaptionChoices = [
        .. Choices.Skip(1).OrderByDescending(k => k.Code is >= 0x70 and <= 0x7B)
            .Select(k => new TalkKey(k.Code, k.ShortLabel)),
        .. Enumerable.Range('0', 10).Select(c => new TalkKey(c, ((char)c).ToString())),
        new(9, "Tab")
    ];
}
