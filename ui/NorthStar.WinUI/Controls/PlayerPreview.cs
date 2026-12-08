using System.ComponentModel;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using NorthStar.Core;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace NorthStar.WinUI.Controls;

public sealed class PlayerPreview : UserControl
{
    private readonly Image image = new() { Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform };
    private SkinTexture? texture;
    private float yaw = -.35f, pitch = .08f;
    private double? pointerX;
    private CancellationTokenSource? loading;
    public PlayerPreview()
    {
        Content = image;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this, "可拖动旋转的 3D 玩家皮肤");
        Loaded += async (_, _) => { App.Workspace.PropertyChanged += WorkspaceChanged; App.Workspace.SkinChanged += SkinChanged; await LoadSkinAsync(); };
        Unloaded += (_, _) => { App.Workspace.PropertyChanged -= WorkspaceChanged; App.Workspace.SkinChanged -= SkinChanged; loading?.Cancel(); };
        PointerPressed += (_, e) => { pointerX = e.GetCurrentPoint(this).Position.X; CapturePointer(e.Pointer); e.Handled = true; };
        PointerMoved += (_, e) => { if (pointerX is not double last) return; var x = e.GetCurrentPoint(this).Position.X; yaw += (float)(x - last) * .015f; pointerX = x; Render(); };
        PointerReleased += (_, e) => { pointerX = null; ReleasePointerCapture(e.Pointer); };
        PointerCaptureLost += (_, _) => pointerX = null;
    }
    private async void WorkspaceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(App.Workspace.SelectedAccount)) await LoadSkinAsync();
    }
    private async void SkinChanged(object? sender, EventArgs e) => await LoadSkinAsync();
    private async Task LoadSkinAsync()
    {
        loading?.Cancel(); loading = new(); var ct = loading.Token;
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Steve.png");
            texture = await DecodeAsync(path, false, ct); Render();
            if (App.Workspace.IsVerification || App.Workspace.SelectedAccount?.Source is not PlayerAccount account) return;
            var skin = await new SkinService(App.Workspace.Core.Authentication, App.Workspace.Core.DataDirectory).GetAsync(account, ct);
            if (skin is null) return;
            var decoded = await DecodeAsync(skin.Path, skin.Slim, ct); ct.ThrowIfCancellationRequested(); texture = decoded; Render();
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* A failed skin lookup leaves the embedded default texture visible. */ }
    }
    internal static async Task<SkinTexture> DecodeAsync(string path, bool slim, CancellationToken ct)
    {
        await using var file = File.OpenRead(path);
        if (file.Length > 1024 * 1024) throw new InvalidDataException("皮肤不能超过 1 MiB。");
        using var random = file.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(random).AsTask(ct);
        if (decoder.DecoderInformation.CodecId != BitmapDecoder.PngDecoderId) throw new InvalidDataException("皮肤必须是 PNG 文件。");
        if (decoder.PixelWidth != 64 || decoder.PixelHeight is not (32 or 64)) throw new InvalidDataException("皮肤尺寸应为 64×64 或 64×32。");
        var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage).AsTask(ct);
        return SkinRenderer.Normalize(pixels.DetachPixelData(), (int)decoder.PixelWidth, (int)decoder.PixelHeight, slim);
    }
    private void Render()
    {
        if (texture is null) return;
        var pixels = SkinRenderer.Render(texture, yaw, pitch);
        var bitmap = new WriteableBitmap(320, 380);
        using var buffer = bitmap.PixelBuffer.AsStream(); buffer.Write(pixels); bitmap.Invalidate(); image.Source = bitmap;
    }
}
