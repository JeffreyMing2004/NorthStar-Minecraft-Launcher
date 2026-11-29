//! YSM（Yes Steve Model）模型库的只读扫描。
//!
//! 模组把模型放在 `<游戏目录>/config/yes_steve_model/` 下：`custom`、`auth` 是玩家自己
//! 丢进去的，`builtin` 是模组自带的，`export` 是 `/ysm export` 导出的，`cache` 是服务器
//! 下发的加密模型。这里只负责把能用文件名和贴图描述出来的部分整理成列表，不碰游戏文件，
//! 也不尝试解密。

use std::path::{Path, PathBuf};

pub const CONFIG_DIR: &str = "config/yes_steve_model";
/// YSM 自己允许套 16 层子目录，这里跟着放宽，再深就不看了。
const MAX_DEPTH: usize = 16;

#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord)]
pub enum Origin {
    Custom,
    Auth,
    Builtin,
    Export,
}

impl Origin {
    fn directory(self) -> &'static str {
        match self {
            Origin::Custom => "custom",
            Origin::Auth => "auth",
            Origin::Builtin => "builtin",
            Origin::Export => "export",
        }
    }

    pub fn label(self) -> &'static str {
        match self {
            Origin::Custom => "本地模型",
            Origin::Auth => "授权模型",
            Origin::Builtin => "模组自带",
            Origin::Export => "导出的模型",
        }
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Model {
    pub name: String,
    pub origin: Origin,
    /// 文件夹格式才有；压缩包和 `.ysm` 是加密或打包的，读不到贴图。
    pub texture: Option<PathBuf>,
    /// 文件夹路径或压缩包路径，用来做列表的稳定 id。
    pub path: PathBuf,
    pub packed: bool,
}

#[derive(Clone, Debug, Default)]
pub struct Library {
    /// 模组 jar 的文件名，None 表示这个实例没装 YSM。
    pub module: Option<String>,
    pub models: Vec<Model>,
    /// 服务器下发的加密模型数量，只能数个数。
    pub server_cached: usize,
}

impl Library {
    #[allow(dead_code)] // 目前只有测试和界面提示用到
    pub fn is_empty(&self) -> bool {
        self.module.is_none()
    }
}

/// 在 `mods` 里找 YSM。名字判断放宽一点：官方叫 yes_steve_model，社区分支可能带别的后缀。
pub fn installed(game_directory: &Path) -> Option<String> {
    let entries = std::fs::read_dir(game_directory.join("mods")).ok()?;
    for entry in entries.flatten() {
        let name = entry.file_name().to_string_lossy().into_owned();
        let lower = name.to_ascii_lowercase();
        if lower.ends_with(".jar")
            && (lower.contains("yes_steve_model")
                || lower.contains("yesstevemodel")
                || lower.starts_with("ysm-"))
        {
            return Some(name);
        }
    }
    None
}

pub fn scan(game_directory: &Path) -> Library {
    let module = installed(game_directory);
    let root = game_directory.join(CONFIG_DIR);
    let mut models = Vec::new();
    for origin in [
        Origin::Custom,
        Origin::Auth,
        Origin::Builtin,
        Origin::Export,
    ] {
        collect(&root.join(origin.directory()), origin, 0, &mut models);
    }
    models.sort_by(|a, b| a.origin.cmp(&b.origin).then_with(|| a.name.cmp(&b.name)));
    let server_cached = std::fs::read_dir(root.join("cache"))
        .map(|entries| entries.flatten().count())
        .unwrap_or(0);
    Library {
        module,
        models,
        server_cached,
    }
}

fn collect(dir: &Path, origin: Origin, depth: usize, out: &mut Vec<Model>) {
    if depth > MAX_DEPTH {
        return;
    }
    let Ok(entries) = std::fs::read_dir(dir) else {
        return;
    };
    for entry in entries.flatten() {
        let path = entry.path();
        let name = entry.file_name().to_string_lossy().into_owned();
        if name.starts_with('.') {
            continue;
        }
        let metadata = match entry.metadata() {
            Ok(metadata) => metadata,
            Err(_) => continue,
        };
        if metadata.is_dir() {
            if is_model_dir(&path) {
                out.push(Model {
                    name: model_name(&path).unwrap_or_else(|| name.clone()),
                    origin,
                    texture: texture_of(&path),
                    packed: false,
                    path,
                });
            } else {
                collect(&path, origin, depth + 1, out);
            }
            continue;
        }
        let lower = name.to_ascii_lowercase();
        if lower.ends_with(".zip") || lower.ends_with(".ysm") {
            out.push(Model {
                name: Path::new(&name)
                    .file_stem()
                    .map(|stem| stem.to_string_lossy().into_owned())
                    .unwrap_or(name),
                origin,
                texture: None,
                packed: true,
                path,
            });
        }
    }
}

/// 有模型 json 又有贴图（或动画）才算一个模型目录，避免把分类文件夹当成模型。
fn is_model_dir(dir: &Path) -> bool {
    let Ok(entries) = std::fs::read_dir(dir) else {
        return false;
    };
    let mut has_json = false;
    let mut has_png = false;
    for entry in entries.flatten() {
        let name = entry.file_name().to_string_lossy().to_ascii_lowercase();
        if name.ends_with(".json") && !name.ends_with("ysm-pack.json") {
            has_json = true;
        }
        if name.ends_with(".png") {
            has_png = true;
        }
        if has_json && has_png {
            return true;
        }
    }
    false
}

/// 模型显示名：先看元数据里的 name / model_name / title，再退回目录名。
fn model_name(dir: &Path) -> Option<String> {
    let entries = std::fs::read_dir(dir).ok()?;
    let mut candidates: Vec<PathBuf> = entries
        .flatten()
        .map(|entry| entry.path())
        .filter(|path| {
            path.extension()
                .is_some_and(|ext| ext.eq_ignore_ascii_case("json"))
        })
        .collect();
    // info.json 是模型作者填名字的地方，优先看它。
    candidates.sort_by_key(|path| {
        let name = path
            .file_name()
            .map(|name| name.to_string_lossy().to_ascii_lowercase())
            .unwrap_or_default();
        if name == "info.json" {
            0
        } else if name.starts_with("ysm") || name.starts_with("pack") {
            1
        } else {
            2
        }
    });
    for path in candidates {
        let Ok(text) = std::fs::read_to_string(&path) else {
            continue;
        };
        let Ok(value) = serde_json::from_str::<serde_json::Value>(&text) else {
            continue;
        };
        for key in ["name", "model_name", "title"] {
            if let Some(name) = value.get(key).and_then(|v| v.as_str()) {
                let name = name.trim();
                if !name.is_empty() {
                    return Some(name.chars().take(48).collect());
                }
            }
        }
        // 基岩版模型把描述写在 minecraft:geometry 里，没有名字就算了。
    }
    None
}

fn texture_of(dir: &Path) -> Option<PathBuf> {
    let entries = std::fs::read_dir(dir).ok()?;
    let mut pngs: Vec<PathBuf> = entries
        .flatten()
        .map(|entry| entry.path())
        .filter(|path| {
            path.extension()
                .is_some_and(|ext| ext.eq_ignore_ascii_case("png"))
        })
        .collect();
    pngs.sort();
    let rank = |path: &PathBuf| {
        let name = path
            .file_name()
            .map(|name| name.to_string_lossy().to_ascii_lowercase())
            .unwrap_or_default();
        if name == "texture.png" || name == "skin.png" {
            0
        } else if name.contains("texture") || name.contains("skin") {
            1
        } else {
            2
        }
    };
    pngs.into_iter().min_by_key(rank)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;

    fn fixture() -> tempfile::TempDir {
        let dir = tempfile::tempdir().unwrap();
        let root = dir.path();
        fs::create_dir_all(root.join("mods")).unwrap();
        fs::write(root.join("mods/yes_steve_model-2.4.0-forge.jar"), b"jar").unwrap();
        fs::write(root.join("mods/sodium.jar"), b"jar").unwrap();
        let custom = root.join(CONFIG_DIR).join("custom");
        fs::create_dir_all(custom.join("阿尔法")).unwrap();
        fs::write(custom.join("阿尔法/model.json"), b"{}").unwrap();
        fs::write(custom.join("阿尔法/texture.png"), b"png").unwrap();
        fs::write(custom.join("阿尔法/info.json"), r#"{"name":"阿尔法娘"}"#).unwrap();
        fs::write(custom.join("贝塔.zip"), b"zip").unwrap();
        let cache = root.join(CONFIG_DIR).join("cache");
        fs::create_dir_all(&cache).unwrap();
        fs::write(cache.join("a1b2c3.ysm"), b"bin").unwrap();
        dir
    }

    #[test]
    fn finds_the_mod_and_local_models_with_their_textures() {
        let dir = fixture();
        let library = scan(dir.path());
        assert_eq!(
            library.module.as_deref(),
            Some("yes_steve_model-2.4.0-forge.jar")
        );
        assert_eq!(library.models.len(), 2);
        let alpha = library
            .models
            .iter()
            .find(|model| model.name == "阿尔法娘")
            .expect("metadata name wins over the folder name");
        assert!(alpha.texture.is_some());
        assert!(!alpha.packed);
        let beta = library
            .models
            .iter()
            .find(|model| model.name == "贝塔")
            .unwrap();
        assert!(beta.packed && beta.texture.is_none());
        assert_eq!(library.server_cached, 1);
    }

    #[test]
    fn instance_without_ysm_reports_no_module() {
        let dir = tempfile::tempdir().unwrap();
        fs::create_dir_all(dir.path().join("mods")).unwrap();
        fs::write(dir.path().join("mods/sodium.jar"), b"jar").unwrap();
        let library = scan(dir.path());
        assert!(library.is_empty());
        assert!(library.models.is_empty());
    }

    #[test]
    fn nested_folders_are_walked_but_classification_folders_are_not_models() {
        let dir = tempfile::tempdir().unwrap();
        let root = dir.path().join(CONFIG_DIR).join("custom");
        fs::create_dir_all(root.join("作者").join("模型")).unwrap();
        fs::write(root.join("作者/模型/model.json"), b"{}").unwrap();
        fs::write(root.join("作者/模型/tex.png"), b"png").unwrap();
        let models = scan(dir.path()).models;
        assert_eq!(models.len(), 1);
        assert_eq!(models[0].name, "模型");
        assert_eq!(models[0].origin, Origin::Custom);
    }
}
