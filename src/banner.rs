//! 首页横幅的自定义背景图片：按需解码、缩放到合适尺寸后上传为纹理。
//! 只在设置里的路径或文件修改时间变化时重新读取，避免每帧解码。

use crate::store::{Banner, BannerStyle};
use egui::{ColorImage, Context, TextureHandle, TextureOptions};

/// 单张背景图的上限，防止误选超大图片把内存吃满。
const MAX_BYTES: u64 = 24 * 1024 * 1024;
/// 横幅最宽约 900 逻辑像素，2048 已足够 2 倍缩放。
const MAX_WIDTH: u32 = 2048;

pub struct BannerView {
    path: String,
    stamp: Option<(u64, std::time::SystemTime)>,
    texture: Option<TextureHandle>,
    error: String,
}

impl BannerView {
    pub fn new() -> Self {
        Self {
            path: String::new(),
            stamp: None,
            texture: None,
            error: String::new(),
        }
    }

    pub fn texture(&self) -> Option<&TextureHandle> {
        self.texture.as_ref()
    }

    /// 图片读取失败时的原因，界面上直接展示。
    pub fn error(&self) -> &str {
        &self.error
    }

    /// 依据当前设置同步纹理；非图片模式或路径为空时释放纹理。
    pub fn sync(&mut self, banner: &Banner, ctx: &Context) {
        let path = banner.image.trim();
        if banner.style != BannerStyle::Image || path.is_empty() {
            self.clear();
            return;
        }
        let stamp = std::fs::metadata(path).ok().and_then(|meta| {
            let modified = meta.modified().ok()?;
            Some((meta.len(), modified))
        });
        if self.path == path && self.stamp == stamp && self.texture.is_some() {
            return;
        }
        self.path = path.to_owned();
        self.stamp = stamp;
        match load(path) {
            Ok(image) => {
                self.texture = Some(ctx.load_texture("home-banner", image, TextureOptions::LINEAR));
                self.error.clear();
            }
            Err(error) => {
                self.texture = None;
                self.error = error;
            }
        }
    }

    fn clear(&mut self) {
        self.path.clear();
        self.stamp = None;
        self.texture = None;
        self.error.clear();
    }
}

impl Default for BannerView {
    fn default() -> Self {
        Self::new()
    }
}

fn load(path: &str) -> Result<ColorImage, String> {
    let meta = std::fs::metadata(path).map_err(|error| format!("无法读取横幅图片：{error}"))?;
    if meta.len() > MAX_BYTES {
        return Err("横幅图片超过 24 MB，请换一张更小的图片。".into());
    }
    let bytes = std::fs::read(path).map_err(|error| format!("无法读取横幅图片：{error}"))?;
    let decoded =
        image::load_from_memory(&bytes).map_err(|error| format!("无法解码横幅图片：{error}"))?;
    let rgba = decoded.to_rgba8();
    let (width, height) = rgba.dimensions();
    if width == 0 || height == 0 {
        return Err("横幅图片的尺寸无效。".into());
    }
    let rgba = if width > MAX_WIDTH {
        let height = ((u64::from(height) * u64::from(MAX_WIDTH) / u64::from(width)).max(1)) as u32;
        image::imageops::resize(
            &rgba,
            MAX_WIDTH,
            height,
            image::imageops::FilterType::Triangle,
        )
    } else {
        rgba
    };
    let (width, height) = rgba.dimensions();
    Ok(ColorImage::from_rgba_unmultiplied(
        [width as usize, height as usize],
        rgba.as_raw(),
    ))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn banner(path: &str) -> Banner {
        Banner {
            style: BannerStyle::Image,
            image: path.into(),
            ..Default::default()
        }
    }

    #[test]
    fn loads_an_image_once_and_reuses_the_texture() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("banner.png");
        image::RgbaImage::from_pixel(320, 120, image::Rgba([12, 34, 56, 255]))
            .save(&path)
            .unwrap();
        let ctx = Context::default();
        let mut view = BannerView::new();
        view.sync(&banner(&path.to_string_lossy()), &ctx);
        assert!(view.error().is_empty(), "{}", view.error());
        let first = view.texture().unwrap().id();
        view.sync(&banner(&path.to_string_lossy()), &ctx);
        assert_eq!(view.texture().unwrap().id(), first);
    }

    #[test]
    fn missing_or_disabled_images_release_the_texture_without_panicking() {
        let ctx = Context::default();
        let mut view = BannerView::new();
        view.sync(&banner("target/test-work/does-not-exist.png"), &ctx);
        assert!(view.texture().is_none());
        assert!(view.error().contains("无法读取横幅图片"));

        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("banner.png");
        image::RgbaImage::from_pixel(64, 64, image::Rgba([1, 2, 3, 255]))
            .save(&path)
            .unwrap();
        view.sync(&banner(&path.to_string_lossy()), &ctx);
        assert!(view.texture().is_some());
        // 切回内置插画后应释放纹理，避免白白占显存
        view.sync(
            &Banner {
                style: BannerStyle::Builtin,
                ..banner(&path.to_string_lossy())
            },
            &ctx,
        );
        assert!(view.texture().is_none());
    }

    #[test]
    fn oversized_images_are_downscaled_before_upload() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("wide.png");
        image::RgbaImage::from_pixel(4096, 1024, image::Rgba([9, 9, 9, 255]))
            .save(&path)
            .unwrap();
        let image = load(&path.to_string_lossy()).unwrap();
        assert_eq!(image.size, [MAX_WIDTH as usize, (MAX_WIDTH / 4) as usize]);
    }
}
