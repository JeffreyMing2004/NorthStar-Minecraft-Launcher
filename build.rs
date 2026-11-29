use std::path::Path;

// CurseForge 的 API Key 不写进源码：构建时从环境变量或本地密钥文件读取，再用
// cargo:rustc-env 注入编译产物。两者都缺失时注入空值，CurseForge 来源随之禁用。
// 注意：注入的值会进入二进制，因此不要把真实 Key 提交到仓库或公开的发布产物。
const KEY_ENV: &str = "NSCL_CURSEFORGE_API_KEY";
const KEY_FILE: &str = ".curseforge-key";
const BASE_ENV: &str = "NSCL_CURSEFORGE_BASE_URL";
const DEFAULT_BASE: &str = "https://api.curseforge.com/v1";

fn main() {
    println!("cargo:rerun-if-changed=assets/nscl.rc");
    println!("cargo:rerun-if-changed=assets/nscl.ico");
    inject_curseforge();
    if std::env::var("CARGO_CFG_TARGET_OS").as_deref() == Ok("windows") {
        embed_resource::compile("assets/nscl.rc", embed_resource::NONE)
            .manifest_optional()
            .expect("failed to embed the NSCL application icon");
    }
}

fn inject_curseforge() {
    println!("cargo:rerun-if-env-changed={KEY_ENV}");
    println!("cargo:rerun-if-env-changed={BASE_ENV}");
    if Path::new(KEY_FILE).exists() {
        println!("cargo:rerun-if-changed={KEY_FILE}");
    }
    println!("cargo:rustc-env={KEY_ENV}={}", key_value());
    println!("cargo:rustc-env={BASE_ENV}={}", base_value());
}

/// 环境变量优先，其次是仓库根目录的密钥文件（一行一个 Key，# 开头为注释）。
fn key_value() -> String {
    if let Ok(value) = std::env::var(KEY_ENV) {
        let value = value.trim();
        if !value.is_empty() {
            return sanitize(value, KEY_ENV);
        }
    }
    let text = std::fs::read_to_string(KEY_FILE).unwrap_or_default();
    let first = text
        .lines()
        .map(str::trim)
        .find(|line| !line.is_empty() && !line.starts_with('#'));
    sanitize(first.unwrap_or_default(), KEY_FILE)
}

fn base_value() -> String {
    let Ok(value) = std::env::var(BASE_ENV) else {
        return DEFAULT_BASE.to_owned();
    };
    if value.trim().is_empty() {
        return DEFAULT_BASE.to_owned();
    }
    let value = sanitize(&value, BASE_ENV);
    let value = value.trim_end_matches('/');
    if !(value.starts_with("https://") || value.starts_with("http://")) {
        println!("cargo:warning={BASE_ENV} must be an http(s) URL; using the default endpoint.");
        return DEFAULT_BASE.to_owned();
    }
    value.to_owned()
}

/// Key 会写进 rustc 的环境变量，含空白、控制字符或长度异常的值直接视为未配置，
/// 避免生成一个必然被服务端拒绝的产物。
fn sanitize(raw: &str, source: &str) -> String {
    let value = raw.trim().trim_matches('"').trim();
    if value.is_empty() {
        return String::new();
    }
    if value.len() > 512 || value.chars().any(|c| c.is_whitespace() || c.is_control()) {
        println!("cargo:warning={source} contains whitespace or control characters; ignored.");
        return String::new();
    }
    value.to_owned()
}
