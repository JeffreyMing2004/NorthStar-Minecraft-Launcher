//! Minecraft skin profiles and validated PNG uploads. No credentials are sent to texture hosts.
use crate::accounts::{Result, Session};
use image::{ImageFormat, ImageReader, RgbaImage};
use reqwest::blocking::{Client, Response, multipart};
use serde::{Deserialize, Serialize};
use std::{
    io::{Cursor, Read},
    path::Path,
    time::Duration,
};

const MAX_BYTES: u64 = 1024 * 1024;

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum Model {
    #[default]
    Classic,
    Slim,
}
#[derive(Serialize, Deserialize)]
struct LocalSkin {
    model: Model,
    png: String,
}
fn local_path(account: &crate::accounts::Account) -> Result<std::path::PathBuf> {
    if account.kind != crate::accounts::AccountKind::Offline
        || !crate::accounts::valid_profile_id(&account.id)
    {
        return Err("仅离线账号支持保存本地预览皮肤。".into());
    }
    let path = crate::store::settings_path()
        .with_file_name("cache")
        .join("local-skins")
        .join(format!("{}.json", account.id));
    for p in path.ancestors() {
        crate::instances::reject_link(p)?;
    }
    Ok(path)
}
pub fn save_local(account: &crate::accounts::Account, path: &Path, model: Model) -> Result<Skin> {
    use base64::Engine;
    let (bytes, skin) = read(path, model)?;
    crate::store::write_json(
        &local_path(account)?,
        &LocalSkin {
            model,
            png: base64::engine::general_purpose::STANDARD.encode(bytes),
        },
    )?;
    Ok(skin)
}
pub fn load_local(account: &crate::accounts::Account) -> Result<Option<Skin>> {
    use base64::Engine;
    let path = local_path(account)?;
    if !path.exists() {
        return Ok(None);
    }
    if std::fs::metadata(&path).map_err(|e| e.to_string())?.len() > 2 * MAX_BYTES {
        return Err("离线预览皮肤记录过大。".into());
    }
    let record: LocalSkin =
        serde_json::from_slice(&std::fs::read(path).map_err(|e| e.to_string())?)
            .map_err(|_| "离线皮肤记录损坏。")?;
    let bytes = base64::engine::general_purpose::STANDARD
        .decode(record.png)
        .map_err(|_| "离线皮肤记录无效。")?;
    png(&bytes, record.model).map(Some)
}
pub fn remove_local(account: &crate::accounts::Account) -> Result<()> {
    match std::fs::remove_file(local_path(account)?) {
        Ok(()) => Ok(()),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(()),
        Err(e) => Err(e.to_string()),
    }
}
impl Model {
    pub fn key(self) -> &'static str {
        if self == Self::Slim {
            "slim"
        } else {
            "classic"
        }
    }
    pub fn label(self) -> &'static str {
        if self == Self::Slim {
            "纤细手臂（Alex）"
        } else {
            "标准手臂（Steve）"
        }
    }
}

#[derive(Clone, Debug)]
pub struct Skin {
    pub pixels: RgbaImage,
    pub model: Model,
}

pub fn png(bytes: &[u8], model: Model) -> Result<Skin> {
    if bytes.len() as u64 > MAX_BYTES {
        return Err("皮肤文件不能超过 1 MiB。".into());
    }
    if image::guess_format(bytes).ok() != Some(ImageFormat::Png) {
        return Err("请选择 PNG 格式的 Minecraft 皮肤。".into());
    }
    let mut reader = ImageReader::with_format(Cursor::new(bytes), ImageFormat::Png);
    let mut limits = image::Limits::default();
    limits.max_image_width = Some(64);
    limits.max_image_height = Some(64);
    limits.max_alloc = Some(1024 * 1024);
    reader.limits(limits);
    let decoded = reader
        .decode()
        .map_err(|_| "皮肤 PNG 损坏或尺寸超出 64×64。")?
        .to_rgba8();
    if decoded.width() != 64 || !matches!(decoded.height(), 32 | 64) {
        return Err("皮肤尺寸必须是 64×64 或传统 64×32。".into());
    }
    if decoded.height() == 32 && model == Model::Slim {
        return Err("传统 64×32 皮肤只支持标准手臂。".into());
    }
    let mut pixels = RgbaImage::new(64, 64);
    image::imageops::overlay(&mut pixels, &decoded, 0, 0);
    if decoded.height() == 32 {
        // Legacy textures share mirrored arms/legs. Normalize them to the modern atlas.
        for (source_x, dest_x) in [(0, 16), (40, 32)] {
            for (sx, sy, w, h, dx, dy) in [
                (4, 16, 4, 4, 4, 48),
                (8, 16, 4, 4, 8, 48),
                (0, 20, 4, 12, 8, 52),
                (4, 20, 4, 12, 4, 52),
                (8, 20, 4, 12, 0, 52),
                (12, 20, 4, 12, 12, 52),
            ] {
                let face = image::imageops::crop_imm(&decoded, source_x + sx, sy, w, h).to_image();
                image::imageops::overlay(
                    &mut pixels,
                    &image::imageops::flip_horizontal(&face),
                    (dest_x + dx).into(),
                    dy.into(),
                );
            }
        }
        if (0..16).all(|y| (32..64).all(|x| pixels.get_pixel(x, y)[3] == 255)) {
            for y in 0..16 {
                for x in 32..64 {
                    pixels.get_pixel_mut(x, y)[3] = 0;
                }
            }
        }
    }
    // Minecraft always treats the base head, body and limbs as opaque.
    for (x, y, w, h) in [(0, 0, 32, 16), (0, 16, 64, 16), (16, 48, 32, 16)] {
        for y in y..y + h {
            for x in x..x + w {
                pixels.get_pixel_mut(x, y)[3] = 255;
            }
        }
    }
    Ok(Skin { pixels, model })
}

pub fn read(path: &Path, model: Model) -> Result<(Vec<u8>, Skin)> {
    let file = std::fs::File::open(path).map_err(|_| "无法读取皮肤文件，请检查路径。")?;
    let mut bytes = Vec::new();
    file.take(MAX_BYTES + 1)
        .read_to_end(&mut bytes)
        .map_err(|_| "读取皮肤文件失败。")?;
    let skin = png(&bytes, model)?;
    Ok((bytes, skin))
}

pub fn default_skin() -> Skin {
    png(include_bytes!("../assets/steve.png"), Model::Classic)
        .expect("embedded Steve texture must be valid")
}

#[derive(Deserialize)]
struct Profile {
    id: String,
    #[serde(default)]
    skins: Vec<ProfileSkin>,
    #[serde(default)]
    capes: Vec<ProfileCape>,
}
#[derive(Deserialize)]
struct ProfileSkin {
    state: String,
    url: String,
    variant: String,
}

#[derive(Deserialize)]
struct ProfileCape {
    id: String,
    state: String,
    url: String,
    #[serde(default)]
    alias: String,
}

#[derive(Clone, Debug)]
pub struct Cape {
    pub id: String,
    pub name: String,
    pub url: String,
    pub active: bool,
}

impl Profile {
    fn capes(self) -> Result<Vec<Cape>> {
        let mut ids = std::collections::BTreeSet::new();
        let mut active = false;
        self.capes
            .into_iter()
            .map(|cape| {
                if cape.id.is_empty()
                    || !matches!(cape.state.as_str(), "ACTIVE" | "INACTIVE")
                    || !ids.insert(cape.id.clone())
                {
                    return Err("披风列表包含无效或重复的标识，请刷新后重试。".into());
                }
                let selected = cape.state == "ACTIVE";
                if selected && active {
                    return Err("披风选中状态无效，请刷新后重试。".into());
                }
                active |= selected;
                Ok(Cape {
                    id: cape.id,
                    name: if cape.alias.trim().is_empty() {
                        "披风".into()
                    } else {
                        cape.alias
                    },
                    url: cape.url,
                    active: selected,
                })
            })
            .collect()
    }
}

pub fn cape_png(bytes: &[u8]) -> Result<RgbaImage> {
    if bytes.len() as u64 > MAX_BYTES || image::guess_format(bytes).ok() != Some(ImageFormat::Png) {
        return Err("披风预览不是有效的 PNG 文件或超过 1 MiB。".into());
    }
    let mut reader = ImageReader::with_format(Cursor::new(bytes), ImageFormat::Png);
    let mut limits = image::Limits::default();
    limits.max_image_width = Some(1024);
    limits.max_image_height = Some(512);
    limits.max_alloc = Some(4 * 1024 * 1024);
    reader.limits(limits);
    let pixels = reader
        .decode()
        .map_err(|_| "无法读取披风预览。")?
        .to_rgba8();
    if pixels.width() < 64
        || !pixels.width().is_multiple_of(64)
        || pixels.height() * 2 != pixels.width()
    {
        return Err("披风预览尺寸无效。".into());
    }
    Ok(pixels)
}

pub struct SkinClient {
    client: Client,
    base: String,
}
impl SkinClient {
    pub fn new() -> Result<Self> {
        Ok(Self {
            client: Client::builder()
                .connect_timeout(Duration::from_secs(10))
                .timeout(Duration::from_secs(25))
                .redirect(reqwest::redirect::Policy::none())
                .user_agent(concat!("NSCL/", env!("CARGO_PKG_VERSION")))
                .build()
                .map_err(|_| "无法创建皮肤服务连接。")?,
            base: "https://api.minecraftservices.com".into(),
        })
    }
    fn profile(&self, session: &Session) -> Result<Profile> {
        let response = self
            .client
            .get(format!("{}/minecraft/profile", self.base))
            .bearer_auth(&session.access_token)
            .send()
            .map_err(|_| "获取角色档案失败，请检查网络。")?;
        let profile: Profile = checked_for(response, "角色")?
            .json()
            .map_err(|_| "角色档案格式无效。")?;
        if profile.id != session.account.id {
            return Err("角色档案与当前账号不一致，请重新登录。".into());
        }
        Ok(profile)
    }
    pub fn current(&self, session: &Session) -> Result<Skin> {
        let profile = self.profile(session)?;
        let Some(skin) = profile.skins.iter().find(|s| s.state == "ACTIVE") else {
            return Ok(default_skin());
        };
        png(
            &self.texture(&skin.url, "皮肤")?,
            if skin.variant == "SLIM" {
                Model::Slim
            } else {
                Model::Classic
            },
        )
    }
    fn texture(&self, address: &str, kind: &str) -> Result<Vec<u8>> {
        let mut url = reqwest::Url::parse(address).map_err(|_| format!("{kind}地址无效。"))?;
        #[cfg(test)]
        let test_url = url.scheme() == "http" && url.host_str() == Some("127.0.0.1");
        #[cfg(not(test))]
        let test_url = false;
        if !test_url {
            if url.host_str() != Some("textures.minecraft.net")
                || !matches!(url.scheme(), "http" | "https")
                || !url.username().is_empty()
                || url.password().is_some()
                || url.port().is_some()
            {
                return Err(format!("角色档案包含不受信任的{kind}地址。"));
            }
            let _ = url.set_scheme("https");
        }
        let response = self
            .client
            .get(url)
            .send()
            .map_err(|_| format!("下载{kind}失败，请稍后重试。"))?;
        let mut bytes = Vec::new();
        checked_for(response, kind)?
            .take(MAX_BYTES + 1)
            .read_to_end(&mut bytes)
            .map_err(|_| format!("读取{kind}失败。"))?;
        Ok(bytes)
    }
    pub fn capes(&self, session: &Session) -> Result<Vec<Cape>> {
        self.profile(session)?.capes()
    }
    pub fn cape_texture(&self, cape: &Cape) -> Result<RgbaImage> {
        cape_png(&self.texture(&cape.url, "披风")?)
    }
    pub fn select_cape(&self, session: &Session, id: Option<&str>) -> Result<Vec<Cape>> {
        let capes = self.capes(session)?;
        if let Some(id) = id
            && !capes.iter().any(|cape| cape.id == id)
        {
            return Err("当前账号不拥有这件披风，请刷新列表。".into());
        }
        if capes.iter().find(|cape| cape.active).map(|c| c.id.as_str()) == id {
            return Ok(capes);
        }
        let address = format!("{}/minecraft/profile/capes/active", self.base);
        let request = if let Some(id) = id {
            self.client
                .put(address)
                .json(&serde_json::json!({ "capeId": id }))
        } else {
            self.client.delete(address)
        };
        checked_for(
            request
                .bearer_auth(&session.access_token)
                .send()
                .map_err(|_| "切换披风失败，请检查网络并刷新列表确认当前状态。")?,
            "披风",
        )?;
        let capes = self.capes(session)?;
        if capes.iter().find(|cape| cape.active).map(|c| c.id.as_str()) != id {
            return Err("披风切换已提交，但服务器状态尚未更新，请刷新列表。".into());
        }
        Ok(capes)
    }
    pub fn upload(&self, session: &Session, bytes: Vec<u8>, model: Model) -> Result<()> {
        png(&bytes, model)?;
        self.profile(session)?;
        let file = multipart::Part::bytes(bytes)
            .file_name("skin.png")
            .mime_str("image/png")
            .map_err(|_| "无法准备皮肤上传。")?;
        let response = self
            .client
            .post(format!("{}/minecraft/profile/skins", self.base))
            .bearer_auth(&session.access_token)
            .multipart(
                multipart::Form::new()
                    .text("variant", model.key())
                    .part("file", file),
            )
            .send()
            .map_err(|_| "上传皮肤失败，请检查网络后重试。")?;
        checked(response)?;
        Ok(())
    }
}

/// LittleSkin exposes a Mojang-compatible Yggdrasil API for public skin lookup.
/// Only the player name is sent; no launcher credentials ever reach this host.
const LITTLESKIN_BASE: &str = "https://littleskin.cn";

#[derive(Deserialize)]
struct LittleskinEntry {
    id: String,
}

#[derive(Deserialize)]
struct LittleskinProfile {
    id: String,
    #[serde(default)]
    properties: Vec<LittleskinProperty>,
}

#[derive(Deserialize)]
struct LittleskinProperty {
    name: String,
    value: String,
}

#[derive(Deserialize)]
struct LittleskinTextures {
    #[serde(default)]
    textures: std::collections::BTreeMap<String, LittleskinTexture>,
}

#[derive(Deserialize)]
struct LittleskinTexture {
    url: String,
    #[serde(default)]
    metadata: Option<LittleskinTextureMeta>,
}

#[derive(Deserialize)]
struct LittleskinTextureMeta {
    #[serde(default)]
    model: String,
}

pub struct LittleskinClient {
    client: Client,
    base: String,
}

impl LittleskinClient {
    pub fn new() -> Result<Self> {
        Ok(Self {
            client: Client::builder()
                .connect_timeout(Duration::from_secs(10))
                .timeout(Duration::from_secs(25))
                .redirect(reqwest::redirect::Policy::none())
                .user_agent(concat!("NSCL/", env!("CARGO_PKG_VERSION")))
                .build()
                .map_err(|_| "无法创建 LittleSkin 连接。")?,
            base: LITTLESKIN_BASE.into(),
        })
    }

    /// Looks the player up by name and downloads the skin currently bound to it.
    pub fn fetch(&self, name: &str) -> Result<Skin> {
        crate::minecraft::validate_player_name(name)?;
        let id = self.identifier(name)?;
        let textures = self.textures(&id)?;
        let texture = textures
            .textures
            .get("SKIN")
            .ok_or_else(|| "该玩家在 LittleSkin 上没有已上传的皮肤。".to_string())?;
        let model = if texture
            .metadata
            .as_ref()
            .is_some_and(|meta| meta.model.eq_ignore_ascii_case("slim"))
        {
            Model::Slim
        } else {
            Model::Classic
        };
        png(&self.texture(&texture.url)?, model)
    }

    /// Looks the player up by name and downloads the cape currently equipped on LittleSkin.
    pub fn fetch_cape(&self, name: &str) -> Result<RgbaImage> {
        crate::minecraft::validate_player_name(name)?;
        let id = self.identifier(name)?;
        let textures = self.textures(&id)?;
        let cape = textures
            .textures
            .get("CAPE")
            .ok_or_else(|| "该玩家在 LittleSkin 上没有披风。".to_string())?;
        cape_png(&self.texture(&cape.url)?)
    }

    fn identifier(&self, name: &str) -> Result<String> {
        let response = self
            .client
            .post(format!(
                "{}/api/yggdrasil/api/profiles/minecraft",
                self.base
            ))
            .json(&[name])
            .send()
            .map_err(|_| "连接 LittleSkin 失败，请检查网络。")?;
        let entries: Vec<LittleskinEntry> = checked_littleskin(response)?
            .json()
            .map_err(|_| "LittleSkin 返回的玩家资料格式无效。")?;
        entries
            .into_iter()
            .next()
            .map(|entry| entry.id)
            .ok_or_else(|| format!("LittleSkin 上未找到玩家「{name}」，将显示默认皮肤。"))
    }

    fn textures(&self, id: &str) -> Result<LittleskinTextures> {
        use base64::Engine;
        if id.len() != 32 || !id.bytes().all(|b| b.is_ascii_hexdigit()) {
            return Err("LittleSkin 返回的玩家标识无效。".into());
        }
        let profile: LittleskinProfile = checked_littleskin(
            self.client
                .get(format!(
                    "{}/api/yggdrasil/sessionserver/session/minecraft/profile/{id}",
                    self.base
                ))
                .send()
                .map_err(|_| "读取 LittleSkin 皮肤资料失败，请稍后重试。")?,
        )?
        .json()
        .map_err(|_| "LittleSkin 皮肤资料格式无效。")?;
        if profile.id != id {
            return Err("LittleSkin 皮肤资料与玩家不一致。".into());
        }
        let property = profile
            .properties
            .iter()
            .find(|property| property.name == "textures")
            .ok_or_else(|| "该玩家在 LittleSkin 上没有已上传的皮肤。".to_string())?;
        let decoded = base64::engine::general_purpose::STANDARD
            .decode(property.value.trim().as_bytes())
            .map_err(|_| "LittleSkin 皮肤资料编码无效。")?;
        serde_json::from_slice(&decoded).map_err(|_| "LittleSkin 皮肤资料格式无效。".into())
    }

    fn texture(&self, address: &str) -> Result<Vec<u8>> {
        let url = reqwest::Url::parse(address).map_err(|_| "LittleSkin 皮肤地址无效。")?;
        #[cfg(test)]
        let test_url = url.scheme() == "http" && url.host_str() == Some("127.0.0.1");
        #[cfg(not(test))]
        let test_url = false;
        if !test_url {
            let host = url.host_str().unwrap_or_default();
            let trusted = matches!(host, "littleskin.cn" | "textures.littleskin.cn");
            if !trusted
                || url.scheme() != "https"
                || !url.username().is_empty()
                || url.password().is_some()
                || url.port().is_some()
            {
                return Err("LittleSkin 皮肤地址不在受信任域名内。".into());
            }
        }
        let response = self
            .client
            .get(url)
            .send()
            .map_err(|_| "下载 LittleSkin 皮肤失败，请稍后重试。")?;
        let mut bytes = Vec::new();
        checked_littleskin(response)?
            .take(MAX_BYTES + 1)
            .read_to_end(&mut bytes)
            .map_err(|_| "读取 LittleSkin 皮肤失败。")?;
        Ok(bytes)
    }
}

fn checked_littleskin(response: Response) -> Result<Response> {
    let status = response.status();
    if status.is_success() {
        return Ok(response);
    }
    Err(match status.as_u16() {
        404 | 204 => "LittleSkin 上没有这个玩家的皮肤。".into(),
        429 => "LittleSkin 请求过于频繁，请稍后重试。".into(),
        code => format!("LittleSkin 请求失败（HTTP {code}）。"),
    })
}

fn littleskin_cache_path(name: &str) -> Result<std::path::PathBuf> {
    crate::minecraft::validate_player_name(name)?;
    let path = crate::store::settings_path()
        .with_file_name("cache")
        .join("littleskin")
        .join(format!("{}.png", name.to_ascii_lowercase()));
    for ancestor in path.ancestors() {
        crate::instances::reject_link(ancestor)?;
    }
    Ok(path)
}

pub fn store_littleskin(name: &str, skin: &Skin) -> Result<()> {
    let path = littleskin_cache_path(name)?;
    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent).map_err(|e| e.to_string())?;
    }
    skin.pixels
        .save(&path)
        .map_err(|_| "无法缓存 LittleSkin 皮肤。")?;
    std::fs::write(path.with_extension("model"), skin.model.key()).map_err(|e| e.to_string())?;
    Ok(())
}

pub fn cached_littleskin(name: &str) -> Option<Skin> {
    let path = littleskin_cache_path(name).ok()?;
    if !path.exists() {
        return None;
    }
    let model = if std::fs::read_to_string(path.with_extension("model"))
        .ok()
        .as_deref()
        == Some("slim")
    {
        Model::Slim
    } else {
        Model::Classic
    };
    read(&path, model).ok().map(|(_, skin)| skin)
}

/// Fetches a player skin from LittleSkin and keeps a local copy for offline use.
pub fn littleskin(name: &str) -> Result<Skin> {
    let skin = LittleskinClient::new()?.fetch(name)?;
    let _ = store_littleskin(name, &skin);
    Ok(skin)
}

fn littleskin_cape_path(name: &str) -> Result<std::path::PathBuf> {
    let path = littleskin_cache_path(name)?;
    Ok(path.with_extension("cape.png"))
}

pub fn store_littleskin_cape(name: &str, pixels: &RgbaImage) -> Result<()> {
    let path = littleskin_cape_path(name)?;
    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent).map_err(|e| e.to_string())?;
    }
    pixels
        .save(&path)
        .map_err(|_| "无法缓存 LittleSkin 披风。".into())
}

pub fn cached_littleskin_cape(name: &str) -> Option<RgbaImage> {
    let path = littleskin_cape_path(name).ok()?;
    let bytes = std::fs::read(path).ok()?;
    cape_png(&bytes).ok()
}

/// Fetches the equipped cape of a player from LittleSkin and keeps a local copy.
pub fn littleskin_cape(name: &str) -> Result<RgbaImage> {
    let pixels = LittleskinClient::new()?.fetch_cape(name)?;
    let _ = store_littleskin_cape(name, &pixels);
    Ok(pixels)
}

fn checked(response: Response) -> Result<Response> {
    checked_for(response, "皮肤")
}
fn checked_for(response: Response, kind: &str) -> Result<Response> {
    let status = response.status();
    if status.is_success() {
        return Ok(response);
    }
    Err(match status.as_u16() {
        400 => format!("{kind}选择无效，请刷新列表后重试。"),
        401 => format!("{kind}服务登录已过期，请重新登录后重试。"),
        403 => format!("{kind}服务拒绝访问，请检查账号授权或联系启动器维护者。"),
        429 => format!("{kind}操作过于频繁，请稍后重试。"),
        _ => format!("{kind}服务请求失败（HTTP {}）。", status.as_u16()),
    })
}

#[cfg(test)]
mod tests;
