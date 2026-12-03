// 可視化クリップの描画（段階A・A3）。
// エフェクトが実質的に効いていないときは従来どおり VisualizationRenderer.DrawClip で
// 直接描く（従来の見た目・ピクセルを変えない）。エフェクトが効いているときは
// テキストクリップ（TextClipRenderer）と同じ方式で、フルフレームの透明
// オフスクリーンに変換なしで描いてから ClipCompositor のエフェクト経路に通す。
// フルフレームにするのは、ビネットなどフレーム相対のエフェクトの意味と
// fit 倍率（=1）を映像クリップと揃えるため。位置・回転・拡大率・不透明度・
// 色調補正・ブレンドはパイプライン側が付けるので、オフスクリーンでは
// 中心・回転なし・拡大率1・不透明・通常ブレンドで描く。
// プレビューと書き出しは同じ RenderFrameAsync を通るため、両方に同じく反映される。

using Editor.Core;
using SkiaSharp;

namespace Editor.Render;

/// <summary>可視化クリップの描画（エフェクト経路への振り分け）。</summary>
internal static class VisualizationClipRenderer
{
    internal static void Draw(
        SKCanvas canvas, Clip clip, EvaluatedClipState state, EditorProject project,
        double timelineFrame, int width, int height,
        IAudioVisualizationProvider? provider, ClipCompositor compositor)
    {
        // エフェクト無し（色調補正も既定値）なら従来の直接描画そのまま。
        // オフスクリーン経由では Premul の丸めが入るため、エフェクト無しの
        // 描画結果を従来とビット単位で同じに保つには直接描画が要る。
        if (!HasActiveEffect(state))
        {
            VisualizationRenderer.DrawClip(canvas, clip, state, project, timelineFrame, width, height, provider);
            return;
        }

        // オフスクリーンへは変換・不透明度・ブレンドを付けずに描く
        // （それらはパイプライン側が付ける。二重に付けない）。
        var offscreenState = new EvaluatedClipState
        {
            Clip = state.Clip,
            Frame = state.Frame,
            TimeSeconds = state.TimeSeconds,
            Opacity = 1.0,
            Scale = 1.0,
            RotationDegrees = 0,
            PositionX = 0,
            PositionY = 0,
            Brightness = 0,
            Contrast = 1.0,
            BlendMode = BlendMode.Normal,
            Effects = Array.Empty<ClipEffect>(),
            Visualization = state.Visualization,
            TextAnimation = state.TextAnimation
        };

        using var offscreen = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var offCanvas = new SKCanvas(offscreen))
        {
            offCanvas.Clear(SKColors.Transparent);
            VisualizationRenderer.DrawClip(offCanvas, clip, offscreenState, project, timelineFrame, width, height, provider);
        }

        // パイプラインに渡す状態：オフスクリーンは最終フレームサイズで描いてあるため
        // Scale はパイプライン側の fit（=1）と合わせてそのまま使う。
        // DrawClip が使った評価済み可視化設定はオフスクリーン側で消費済み。
        var pipelineState = new EvaluatedClipState
        {
            Clip = state.Clip,
            Frame = state.Frame,
            TimeSeconds = state.TimeSeconds,
            Opacity = state.Opacity,
            Scale = state.Scale,
            RotationDegrees = state.RotationDegrees,
            PositionX = state.PositionX,
            PositionY = state.PositionY,
            Brightness = state.Brightness,
            Contrast = state.Contrast,
            BlendMode = state.BlendMode,
            Effects = state.Effects,
            Visualization = state.Visualization,
            TextAnimation = state.TextAnimation
        };
        compositor.DrawBitmapWithTransform(canvas, offscreen, pipelineState, width, height);
    }

    /// <summary>
    /// 描画に実際に変化を与えるエフェクト（または既定値でない色調補正）があるか。
    /// 判定は ClipCompositor 側のガード（量 0 なら何もしない等）と揃える。
    /// キー系は可視化では映像クリップと同じく有効（存在すれば適用される）。
    /// </summary>
    private static bool HasActiveEffect(EvaluatedClipState state)
    {
        if (Math.Abs(state.Brightness) > 1e-6 || Math.Abs(state.Contrast - 1.0) > 1e-6)
            return true;
        foreach (var effect in state.Effects)
        {
            if (EffectIsActive(effect))
                return true;
        }
        return false;
    }

    /// <summary>そのエフェクトが量 0 などで実質無効か。DrawBitmapWithTransform 内の各ガードと対応する。</summary>
    private static bool EffectIsActive(ClipEffect effect) => effect.Kind switch
    {
        // キー系は存在すれば画素処理が走る（しきい値が Amount）。
        EffectKind.ChromaKey => true,
        EffectKind.LuminanceKey => true,
        EffectKind.Blur => effect.Amount > 0,
        EffectKind.Glow => effect.Amount > 0,
        EffectKind.RgbShift => effect.Amount > 0,
        EffectKind.Slice => effect.Amount > 0,
        EffectKind.Warp => effect.Amount > 0,
        EffectKind.Mosaic => effect.Amount >= 2,
        EffectKind.Vignette => effect.Amount > 0,
        EffectKind.Echo => effect.Amount > 0,
        EffectKind.Invert => effect.Amount > 0,
        EffectKind.HueShift => Math.Abs(effect.Amount) > 1e-6,
        EffectKind.Saturation => Math.Abs(effect.Amount - 1) > 1e-6,
        EffectKind.Monochrome => effect.Amount > 0,
        EffectKind.Sepia => effect.Amount > 0,
        EffectKind.Posterize => true,
        EffectKind.Noise => effect.Amount > 0,
        EffectKind.ChromaticAberration => effect.Amount > 0,
        EffectKind.Fisheye => effect.Amount > 0,
        EffectKind.VhsGlitch => effect.Amount > 0,
        EffectKind.DropShadow => effect.Amount > 0,
        EffectKind.FilmGrain => effect.Amount > 0,
        EffectKind.ZoomBlur => effect.Amount > 0,
        EffectKind.MotionBlur => effect.Amount > 0,
        EffectKind.ToneCurve => Math.Abs(effect.Amount) > 1e-6
            || Math.Abs(effect.Midtones) > 1e-6 || Math.Abs(effect.Radius) > 1e-6,
        EffectKind.Kaleidoscope => true,
        EffectKind.Bloom => effect.Amount > 0,
        EffectKind.LightLeak => effect.Amount > 0,
        EffectKind.PixelSort => effect.Amount > 0,
        EffectKind.Wave => effect.Amount > 0,
        EffectKind.Mirror => true,
        EffectKind.Twirl => Math.Abs(effect.Amount) > 1e-6,
        EffectKind.Displacement => effect.Amount > 0,
        EffectKind.Bulge => effect.Amount > 0,
        EffectKind.WaterRipple => effect.Amount > 0,
        EffectKind.ColorTemp => Math.Abs(effect.Amount) > 1e-6,
        EffectKind.Levels => effect.Amount > 0 || effect.Radius < 1 || Math.Abs(effect.Midtones - 1) > 1e-6,
        EffectKind.SplitTone => effect.Midtones > 0,
        EffectKind.GradientMap => true,
        EffectKind.OldFilm => effect.Amount > 0,
        EffectKind.Letterbox => effect.Amount > 0,
        EffectKind.Scanlines => effect.Amount > 0,
        EffectKind.Halftone => true,
        EffectKind.EdgeDetect => effect.Amount > 0,
        EffectKind.Solarize => effect.Amount < 1,
        EffectKind.Kuwahara => effect.Radius > 0,
        EffectKind.TiltShift => effect.Amount > 0,
        EffectKind.Sharpen => effect.Amount > 0,
        EffectKind.Emboss => effect.Amount > 0,
        EffectKind.Lut => effect.Amount > 0,
        _ => false
    };
}
