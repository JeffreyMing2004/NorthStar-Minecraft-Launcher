//! 实例详情里的「YSM 模型」页：列出实例能用的模型和它们的贴图。
//!
//! 只做展示：模型选择在游戏里按 Alt + Y 改，服务器下发的模型存在 `cache` 里且是加密的，
//! 这里只能数出个数。

use crate::{app, theme, ysm};
use egui::{RichText, Sense, TextureHandle, TextureOptions, Ui, Vec2};
use std::collections::BTreeMap;
use std::path::{Path, PathBuf};

const TILE: f32 = 96.0;

#[derive(Default)]
pub struct Viewer {
    key: Option<(PathBuf, String)>,
    library: Option<ysm::Library>,
    textures: BTreeMap<PathBuf, (u64, TextureHandle)>,
    /// 每个游戏目录是否装了 YSM；页签每帧都会问一次，别每次都读 mods 目录。
    probe: BTreeMap<PathBuf, bool>,
}

impl Viewer {
    /// 换实例时重新扫描一次；同一个实例不重复读目录。
    fn sync(&mut self, ctx: &egui::Context, game_dir: &Path, instance: &str) {
        let key = (game_dir.to_path_buf(), instance.to_owned());
        if self.key.as_ref() == Some(&key) && self.library.is_some() {
            return;
        }
        self.key = Some(key);
        self.library = Some(ysm::scan(game_dir));
        self.textures.clear();
        ctx.request_repaint();
    }

    /// 这个游戏目录里有没有 YSM。结果会缓存，重新扫描时清掉。
    pub fn has_models(&mut self, game_dir: &Path) -> bool {
        if let Some(found) = self.probe.get(game_dir) {
            return *found;
        }
        let found = ysm::installed(game_dir).is_some();
        self.probe.insert(game_dir.to_path_buf(), found);
        found
    }

    /// 贴图按路径 + 修改时间缓存；读不出来就返回 None，交给界面画占位。
    fn texture(&mut self, ctx: &egui::Context, path: &PathBuf) -> Option<TextureHandle> {
        let meta = std::fs::metadata(path).ok()?;
        let stamp = meta.len()
            ^ meta
                .modified()
                .ok()?
                .duration_since(std::time::UNIX_EPOCH)
                .ok()?
                .as_secs();
        if let Some((cached, handle)) = self.textures.get(path)
            && *cached == stamp
        {
            return Some(handle.clone());
        }
        let handle = ctx.load_texture(
            format!("ysm-{}", path.display()),
            decode(path)?,
            TextureOptions::LINEAR,
        );
        self.textures.insert(path.clone(), (stamp, handle.clone()));
        Some(handle)
    }
}

fn decode(path: &Path) -> Option<egui::ColorImage> {
    let bytes = std::fs::read(path).ok()?;
    let image = image::load_from_memory(&bytes).ok()?;
    let rgba = image.to_rgba8();
    let (width, height) = rgba.dimensions();
    if width == 0 || height == 0 {
        return None;
    }
    Some(egui::ColorImage::from_rgba_unmultiplied(
        [width as usize, height as usize],
        rgba.as_raw(),
    ))
}

pub fn show(ui: &mut Ui, app: &mut crate::app::NsclApp, instance: &nscl::instances::Instance) {
    let root = crate::store::game_directory(&app.settings);
    let Ok(game_dir) = instance.game_directory(&root) else {
        app::body(ui, "读不到这个实例的游戏目录。");
        return;
    };
    app.ysm.sync(ui.ctx(), &game_dir, &instance.id);
    let Some(library) = app.ysm.library.clone() else {
        return;
    };
    let Some(module) = library.module.clone() else {
        app::body(ui, "这个实例没装 YSM。");
        app::hint(
            ui,
            "把 Yes Steve Model 的 jar 放进 mods 目录，装好后再回来。",
        );
        return;
    };

    ui.horizontal(|ui| {
        ui.label(
            RichText::new(module)
                .size(13.0)
                .family(theme::bold_family())
                .color(theme::body_text()),
        );
        app::badge_muted(ui, &format!("{} 个模型", library.models.len()));
        if ui.button("重新扫描").clicked() {
            app.ysm.library = None;
            app.ysm.key = None;
            app.ysm.probe.clear();
        }
    });
    ui.add_space(6.0);
    app::hint(
        ui,
        "模型取自 config/yes_steve_model。换模型在游戏里按 Alt + Y，启动器这边只能看。",
    );
    ui.add_space(16.0);

    if library.models.is_empty() {
        app::body(ui, "还没有可用的模型。");
        app::hint(
            ui,
            "把模型文件夹或 .zip / .ysm 放进 config/yes_steve_model/custom，再点重新扫描。",
        );
    } else {
        let width = tile_width(ui.available_width());
        let textures: Vec<Option<TextureHandle>> = library
            .models
            .iter()
            .map(|model| {
                model
                    .texture
                    .as_ref()
                    .and_then(|path| app.ysm.texture(ui.ctx(), path))
            })
            .collect();
        // 外层已是滚动区域，这里直接铺开，模型多了跟着一起翻。
        ui.horizontal_wrapped(|ui| {
            ui.spacing_mut().item_spacing = Vec2::new(12.0, 12.0);
            for (index, model) in library.models.iter().enumerate() {
                tile(ui, model, width, textures[index].as_ref());
            }
        });
    }

    if library.server_cached > 0 {
        ui.add_space(18.0);
        ui.separator();
        ui.add_space(12.0);
        app::body(
            ui,
            &format!(
                "服务器同步下来 {} 个模型，存在 cache 里且是加密的，读不出名字和贴图。",
                library.server_cached
            ),
        );
        app::hint(
            ui,
            "想知道谁在服务器里用哪个模型，只能进游戏按 Alt + Y 看。",
        );
    }
}

/// 整张卡片自己画：贴图、名字、来源都按固定坐标落位，行高不会因为
/// 名字长短而抖动，横向换行交给 egui。
fn tile(ui: &mut Ui, model: &ysm::Model, width: f32, texture: Option<&TextureHandle>) {
    let (rect, response) = ui.allocate_exact_size(Vec2::new(width, TILE + 56.0), Sense::hover());
    let painter = ui.painter();
    painter.rect_filled(rect, 14.0, theme::card_bg());
    painter.rect_stroke(
        rect,
        14.0,
        egui::Stroke::new(1.0, theme::card_border()),
        egui::StrokeKind::Inside,
    );
    let image = egui::Rect::from_min_size(
        rect.min + Vec2::new(10.0, 10.0),
        Vec2::new(width - 20.0, TILE),
    );
    painter.rect_filled(image, 10.0, theme::input_bg());
    match texture {
        Some(texture) => {
            painter.image(
                texture.id(),
                egui::Rect::from_center_size(
                    image.center(),
                    fit(texture.size_vec2(), image.size()),
                ),
                egui::Rect::from_min_max(egui::pos2(0.0, 0.0), egui::pos2(1.0, 1.0)),
                egui::Color32::WHITE,
            );
        }
        None => {
            painter.text(
                image.center(),
                egui::Align2::CENTER_CENTER,
                if model.packed {
                    "打包格式"
                } else {
                    "没有贴图"
                },
                egui::FontId::proportional(12.0),
                theme::hint(),
            );
        }
    }
    single_line(
        painter,
        egui::pos2(rect.left() + 12.0, image.bottom() + 9.0),
        &model.name,
        13.0,
        theme::body_text(),
        width - 24.0,
    );
    single_line(
        painter,
        egui::pos2(rect.left() + 12.0, image.bottom() + 27.0),
        model.origin.label(),
        11.0,
        theme::hint(),
        width - 24.0,
    );
    response
        .on_hover_text(model.path.display().to_string())
        .on_hover_cursor(egui::CursorIcon::Help);
}

/// 一行文字，超宽截断加省略号。
fn single_line(
    painter: &egui::Painter,
    pos: egui::Pos2,
    text: &str,
    size: f32,
    color: egui::Color32,
    width: f32,
) {
    let mut job = egui::text::LayoutJob::simple_singleline(
        text.to_owned(),
        egui::FontId::proportional(size),
        color,
    );
    job.wrap = egui::text::TextWrapping {
        max_width: width.max(24.0),
        max_rows: 1,
        break_anywhere: true,
        overflow_character: Some('…'),
    };
    let galley = painter.layout_job(job);
    painter.galley(pos, galley, color);
}

/// 按可用宽度切列：卡片不窄于 124、不宽于 168，铺满一行不留大缝。
fn tile_width(available: f32) -> f32 {
    let columns = ((available + 12.0) / 162.0).floor().max(1.0);
    ((available - 12.0 * (columns - 1.0)) / columns).clamp(124.0, 168.0)
}

fn fit(image: Vec2, box_size: Vec2) -> Vec2 {
    if image.x <= 0.0 || image.y <= 0.0 {
        return box_size;
    }
    image * (box_size.x / image.x).min(box_size.y / image.y)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn fit_keeps_aspect_ratio_and_stays_inside_the_box() {
        assert_eq!(
            fit(Vec2::new(64.0, 32.0), Vec2::new(96.0, 96.0)),
            Vec2::new(96.0, 48.0)
        );
        assert_eq!(
            fit(Vec2::new(32.0, 128.0), Vec2::new(96.0, 96.0)),
            Vec2::new(24.0, 96.0)
        );
    }

    #[test]
    fn zero_sized_images_do_not_produce_nan() {
        assert_eq!(
            fit(Vec2::ZERO, Vec2::new(96.0, 96.0)),
            Vec2::new(96.0, 96.0)
        );
    }
}
