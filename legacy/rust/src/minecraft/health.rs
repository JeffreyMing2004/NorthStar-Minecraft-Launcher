use super::{
    Downloader, InstalledVersion, LoaderVersion, Result,
    download::{Job, safe_join, verified},
    install::{self, Platform, read_json},
    model::{AssetIndex, Version},
};
use crate::{
    instances::{self, Instance},
    store::Settings,
};
use serde::{Deserialize, Serialize};
use std::path::{Path, PathBuf};

#[derive(Clone, Serialize, Deserialize, PartialEq, Eq)]
enum Runtime {
    Managed {
        minecraft: String,
        loader: Option<LoaderVersion>,
    },
    External,
}

#[derive(Clone, Serialize, Deserialize)]
pub struct RepairPlan {
    pub root: PathBuf,
    pub instance: Instance,
    runtime: Option<Runtime>,
    pub repair_runtime: bool,
    pub java_major: Option<u32>,
}

#[derive(Clone)]
pub struct Check {
    pub title: String,
    pub detail: String,
    pub passed: bool,
}

#[derive(Clone)]
pub struct Report {
    pub plan: RepairPlan,
    pub checks: Vec<Check>,
    pub warnings: Vec<String>,
}
impl Report {
    pub fn ready(&self) -> bool {
        self.checks.iter().all(|c| c.passed)
    }
    pub fn repairable(&self) -> bool {
        (self.plan.repair_runtime && self.plan.runtime.is_some()) || self.plan.java_major.is_some()
    }
}

fn installed(root: &Path, id: &str) -> Result<InstalledVersion> {
    let marker = safe_join(root, &format!("versions/{id}/nscl-instance.json"))?;
    if marker.exists() {
        let value: InstalledVersion = read_json(&marker)?;
        if value.id != id {
            return Err("安装记录与实例版本不一致。".into());
        }
        Ok(value)
    } else {
        super::external::describe(root, id)
    }
}

fn runtime(version: &InstalledVersion) -> Result<Runtime> {
    if version.external {
        return Ok(Runtime::External);
    }
    if let Some(loader) = &version.loader {
        if loader.id()? != version.id {
            return Err("加载器安装记录不一致，请重新导入该实例。".into());
        }
        Ok(Runtime::Managed {
            minecraft: loader.minecraft.clone(),
            loader: Some(loader.clone()),
        })
    } else {
        super::validate_id(&version.id)?;
        Ok(Runtime::Managed {
            minecraft: version.id.clone(),
            loader: None,
        })
    }
}

fn profile(root: &Path, installed: &InstalledVersion) -> Result<(Version, PathBuf)> {
    let id = &installed.id;
    if installed.external {
        return super::external::prepare(root, id, &Platform::current());
    }
    if installed.platform != Platform::current().key() {
        return Err("游戏运行文件属于其他操作系统，需要重新安装。".into());
    }
    let metadata = safe_join(root, &format!("versions/{id}/{id}.json"))?;
    if !verified(&metadata, &installed.metadata_sha1, None)? {
        return Err("版本配置缺失或校验失败。".into());
    }
    let version: Version = read_json(&metadata)?;
    if version.id != *id || version.inherits_from.is_some() {
        return Err("版本配置未完成合并。".into());
    }
    Ok((
        version,
        safe_join(root, &format!("versions/{id}/{id}.jar"))?,
    ))
}

fn jobs(
    root: &Path,
    installed: &InstalledVersion,
    d: &Downloader,
    repair_index: bool,
) -> Result<Vec<Job>> {
    let (version, client) = profile(root, installed)?;
    let index_path = safe_join(
        root,
        &format!("assets/indexes/{}.json", version.asset_index.id),
    )?;
    let index_job = install::artifact_job(&version.asset_index.artifact, index_path.clone());
    if repair_index {
        d.download(&index_job)?;
    }
    if !verified(&index_path, &index_job.sha1, index_job.size)? {
        return Err("游戏资源索引缺失或校验失败。".into());
    }
    let index: AssetIndex = read_json(&index_path)?;
    let mut jobs = install::plan(root, &version, &index, &Platform::current())?.jobs;
    let default_client = safe_join(root, &format!("versions/{0}/{0}.jar", version.id))?;
    for job in &mut jobs {
        if job.path == default_client {
            job.path = client.clone();
        }
    }
    for artifact in &installed.extra_files {
        jobs.push(install::artifact_job(
            artifact,
            safe_join(
                &root.join("libraries"),
                artifact.path.as_deref().ok_or("加载器文件缺少路径。")?,
            )?,
        ));
    }
    Ok(jobs)
}

fn check(title: &str, result: Result<String>) -> Check {
    match result {
        Ok(detail) => Check {
            title: title.into(),
            detail,
            passed: true,
        },
        Err(detail) => Check {
            title: title.into(),
            detail,
            passed: false,
        },
    }
}

pub fn inspect(
    root: &Path,
    instance: &Instance,
    settings: &Settings,
    d: &Downloader,
) -> Result<Report> {
    instance.validate()?;
    let root = instances::backup::checked(root)?;
    let effective = instance.effective_settings(settings);
    let mut report = Report {
        plan: RepairPlan {
            root: root.clone(),
            instance: instance.clone(),
            runtime: None,
            repair_runtime: false,
            java_major: None,
        },
        checks: vec![check(
            "游戏目录与磁盘",
            instance
                .game_directory(&root)
                .and_then(|p| super::preflight::directory(&p))
                .map(|()| "目录可写，磁盘空间检查通过。".into()),
        )],
        warnings: Vec::new(),
    };
    d.check_cancelled()?;
    let installed = installed(&root, &instance.version_id);
    if let Ok(version) = &installed {
        report.plan.runtime = runtime(version).ok();
        let java = crate::java::find(effective.configured_java(), version.java_major);
        if java.is_err() && cfg!(windows) {
            report.plan.java_major = Some(version.java_major);
        }
        report.checks.push(check(
            "Java 运行环境",
            java.map(|p| format!("Java {} · {}", version.java_major, p.display())),
        ));
        let memory = if effective.auto_memory {
            crate::memory::automatic(version.java_major, version.loader.is_some())
        } else if !(1024..=32768).contains(&effective.memory) {
            Err("请将游戏内存设置为 1024–32768 MiB。".into())
        } else if crate::memory::status()
            .is_some_and(|s| u64::from(effective.memory) > s.available_mib.saturating_sub(512))
        {
            Err("当前可用内存不足，请关闭其他程序或调低游戏内存。".into())
        } else {
            Ok(effective.memory)
        };
        report.checks.push(check(
            "游戏内存",
            memory.map(|m| format!("预计分配 {m} MiB。")),
        ));
    }
    d.phase("检查游戏、加载器和资源文件", 0);
    let files = installed
        .and_then(|v| jobs(&root, &v, d, false))
        .and_then(|jobs| {
            let mut bad = Vec::new();
            for job in &jobs {
                d.check_cancelled()?;
                if !verified(&job.path, &job.sha1, job.size)? {
                    bad.push(
                        job.path
                            .strip_prefix(&root)
                            .unwrap_or(&job.path)
                            .display()
                            .to_string(),
                    );
                }
            }
            if bad.is_empty() {
                Ok(format!("已校验 {} 个运行文件。", jobs.len()))
            } else {
                Err(format!(
                    "{} 个文件缺失或损坏\n{}",
                    bad.len(),
                    bad.iter().take(30).cloned().collect::<Vec<_>>().join("\n")
                ))
            }
        });
    report.plan.repair_runtime = files.is_err();
    report.checks.push(check("游戏完整性", files));
    d.check_cancelled()?;
    d.phase("检查模组依赖与兼容性", 0);
    let mods = crate::content::check_instance(&root, instance, d).and_then(|audit| {
        report.warnings.extend(audit.warnings);
        if audit.errors.is_empty() {
            Ok(format!("已检查 {} 个模组文件。", audit.checked_files))
        } else {
            Err(audit.errors.join("\n"))
        }
    });
    report.checks.push(check("模组依赖与兼容性", mods));
    if report.plan.repair_runtime && report.plan.runtime.is_none() {
        report
            .warnings
            .push("无法确认原始安装来源，请重新导入或按原版本重新安装。".into());
    }
    d.check_cancelled()?;
    Ok(report)
}

pub fn repair(plan: &RepairPlan, settings: &Settings, d: &Downloader) -> Result<Report> {
    let root = instances::backup::checked(&plan.root)?;
    let mut instance = instances::list(&root)
        .into_iter()
        .find(|i| i.id == plan.instance.id)
        .ok_or("实例已移除，请重新检查。")?;
    if instance != plan.instance {
        return Err("实例设置已变化，请重新检查并确认修复。".into());
    }
    super::preflight::directory(&instance.game_directory(&root)?)?;
    if plan.repair_runtime
        && let Some(expected) = &plan.runtime
        && runtime(&installed(&root, &instance.version_id)?)? != *expected
    {
        return Err("游戏安装来源已变化，请重新检查。".into());
    }
    if let Some(major) = plan.java_major {
        let java = crate::java::install_runtime(major, d)?;
        instance.java_path = Some(java.path.to_string_lossy().into_owned());
    }
    let effective = instance.effective_settings(settings);
    if plan.repair_runtime {
        match &plan.runtime {
            Some(Runtime::Managed { minecraft, loader }) => {
                let entry = super::manifest(d)?
                    .versions
                    .into_iter()
                    .find(|v| v.id == *minecraft)
                    .ok_or("版本列表中找不到原始游戏版本。")?;
                if let Some(loader) = loader {
                    super::install_loader(&root, &entry, loader, effective.configured_java(), d)?;
                } else {
                    super::install(&root, &entry, d)?;
                }
            }
            Some(Runtime::External) => {
                let installed = installed(&root, &instance.version_id)?;
                d.many(&jobs(&root, &installed, d, true)?)?;
            }
            None => {}
        }
    }
    if instance != plan.instance {
        instances::save(&root, &instance)?;
    }
    inspect(&root, &instance, settings, d)
}
