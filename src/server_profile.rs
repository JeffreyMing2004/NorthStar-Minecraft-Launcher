//! 服主分发包：程序目录或游戏目录下的 `nscl-server.json`。
//!
//! 服主把这份文件和启动器一起发出去，就能改掉启动器名字、放公告和链接，
//! 顺手把玩家之间的「联机」入口藏起来。字段全部可选，缺的用默认值。

use serde::{Deserialize, Serialize};
use std::path::{Path, PathBuf};

pub const FILE_NAME: &str = "nscl-server.json";

#[derive(Clone, Debug, Default, Deserialize, Serialize)]
#[serde(default)]
pub struct Profile {
    /// 启动器标题，会替换顶栏的 NorthStar 字样。
    pub name: String,
    /// 顶栏副标题，一般写服务器的一句话介绍。
    pub tagline: String,
    /// 默认实例，按名称或 id 匹配；匹配到就自动选中。
    pub instance: String,
    /// 隐藏顶栏的「联机」页签，入口挪到「更多」里。
    pub hide_multiplayer: bool,
    pub announce: Vec<Announcement>,
    pub links: Vec<Link>,
}

#[derive(Clone, Debug, Default, Deserialize, Serialize)]
#[serde(default)]
pub struct Announcement {
    pub title: String,
    pub body: String,
    /// 纯文本，不解析日期，写「11-29」或「2026-11-29」都行。
    pub date: String,
    /// 置顶的公告会盖过其它条目显示在首页。
    pub pinned: bool,
}

#[derive(Clone, Debug, Default, Deserialize, Serialize)]
#[serde(default)]
pub struct Link {
    pub label: String,
    pub url: String,
}

pub struct Loaded {
    pub profile: Profile,
    pub path: PathBuf,
}

impl Profile {
    /// 有效的标题；没配就退回启动器自己的名字。
    pub fn title(&self) -> &str {
        let name = self.name.trim();
        if name.is_empty() {
            "NorthStar Minecraft Launcher"
        } else {
            name
        }
    }

    /// 首页横幅上显示哪条公告：先看置顶，再取最后一条（数组靠后视为更新）。
    pub fn latest(&self) -> Option<&Announcement> {
        self.announce
            .iter()
            .find(|item| item.pinned && !item.title.trim().is_empty())
            .or_else(|| {
                self.announce
                    .iter()
                    .rev()
                    .find(|item| !item.title.trim().is_empty())
            })
    }

    /// 公告按置顶优先、其余保持原顺序，界面直接照这个顺序画。
    pub fn ordered_announcements(&self) -> Vec<&Announcement> {
        let mut pinned: Vec<&Announcement> = self.announce.iter().filter(|a| a.pinned).collect();
        let rest: Vec<&Announcement> = self.announce.iter().filter(|a| !a.pinned).collect();
        pinned.extend(rest);
        pinned
    }

    pub fn usable_links(&self) -> Vec<&Link> {
        self.links
            .iter()
            .filter(|link| !link.label.trim().is_empty() && !link.url.trim().is_empty())
            .collect()
    }

    pub fn is_empty(&self) -> bool {
        self.name.trim().is_empty()
            && self.tagline.trim().is_empty()
            && self.instance.trim().is_empty()
            && !self.hide_multiplayer
            && self.announce.is_empty()
            && self.links.is_empty()
    }
}

pub fn parse(text: &str) -> Result<Profile, String> {
    serde_json::from_str::<Profile>(text).map_err(|error| {
        let line = error.line();
        if line > 0 {
            format!("{FILE_NAME} 第 {line} 行格式不对：{error}")
        } else {
            format!("{FILE_NAME} 格式不对：{error}")
        }
    })
}

/// 先看程序目录（服主随包发的），再看游戏目录（玩家自己放的）。
/// 第二个返回值是读到但解析失败的原因，界面上要说明白，别静默跳过。
pub fn load(game_directory: &Path) -> (Option<Loaded>, Option<String>) {
    let mut candidates = Vec::new();
    if let Ok(exe) = std::env::current_exe()
        && let Some(dir) = exe.parent()
    {
        candidates.push(dir.join(FILE_NAME));
    }
    if !game_directory.as_os_str().is_empty() {
        candidates.push(game_directory.join(FILE_NAME));
    }
    for path in candidates {
        let text = match std::fs::read_to_string(&path) {
            Ok(text) => text,
            Err(_) => continue,
        };
        return match parse(&text) {
            Ok(profile) if !profile.is_empty() => (Some(Loaded { profile, path }), None),
            Ok(_) => (None, None),
            Err(error) => (None, Some(format!("{}：{error}", path.display()))),
        };
    }
    (None, None)
}

pub fn template() -> String {
    let profile = Profile {
        name: "示例服务器".into(),
        tagline: "客户端一键装好，公告跟着启动器走".into(),
        instance: "Minecraft 1.20.1".into(),
        hide_multiplayer: true,
        announce: vec![
            Announcement {
                title: "周六晚八点双倍经验".into(),
                body: "记得先在启动器里点「校验 / 修复」把客户端更到最新。".into(),
                date: "周六".into(),
                pinned: true,
            },
            Announcement {
                title: "客户端已更新到 1.4".into(),
                body: "新增两个模组，旧客户端进不去服务器。".into(),
                date: "11-27".into(),
                pinned: false,
            },
        ],
        links: vec![Link {
            label: "玩家群".into(),
            url: "https://qm.qq.com/".into(),
        }],
    };
    serde_json::to_string_pretty(&profile).unwrap_or_else(|_| "{}".into())
}

/// 在游戏目录写一份带注释值（示例内容）的模板，已存在就不覆盖。
pub fn write_template(game_directory: &Path) -> Result<PathBuf, String> {
    if game_directory.as_os_str().is_empty() {
        return Err("还没设置游戏目录，先在上面选一个。".into());
    }
    let path = game_directory.join(FILE_NAME);
    if path.exists() {
        return Err(format!("{} 已经在了，要改就直接编辑它。", path.display()));
    }
    std::fs::create_dir_all(game_directory).map_err(|error| format!("建不了游戏目录：{error}"))?;
    std::fs::write(&path, template()).map_err(|error| format!("写不了配置：{error}"))?;
    Ok(path)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn missing_fields_fall_back_to_launcher_defaults() {
        let profile = parse(r#"{"name": "  "}"#).unwrap();
        assert_eq!(profile.title(), "NorthStar Minecraft Launcher");
        assert!(!profile.hide_multiplayer);
        assert!(profile.latest().is_none());
    }

    #[test]
    fn pinned_announcement_wins_over_newer_ones() {
        let profile = parse(
            r#"{
                "announce": [
                    {"title": "周末活动", "pinned": true},
                    {"title": "刚发的通知"}
                ]
            }"#,
        )
        .unwrap();
        assert_eq!(profile.latest().unwrap().title, "周末活动");
        assert_eq!(profile.ordered_announcements()[0].title, "周末活动");
    }

    #[test]
    fn latest_falls_back_to_last_entry_and_skips_blank_titles() {
        let profile =
            parse(r#"{"announce": [{"title": "旧的"}, {"title": "新的"}, {"title": "   "}]}"#)
                .unwrap();
        assert_eq!(profile.latest().unwrap().title, "新的");
    }

    #[test]
    fn template_round_trips_and_hides_multiplayer() {
        let profile = parse(&template()).unwrap();
        assert!(profile.hide_multiplayer);
        assert!(profile.latest().is_some());
        assert_eq!(profile.usable_links().len(), 1);
    }

    #[test]
    fn broken_json_reports_the_line() {
        let error = parse("{\n  \"name\": \"x\",\n  \"announce\": 5\n}").unwrap_err();
        assert!(error.contains("nscl-server.json"));
        assert!(error.contains("行"));
    }
}
