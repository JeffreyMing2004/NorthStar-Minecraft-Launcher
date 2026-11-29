use std::{
    fs,
    io::{Read, Seek, SeekFrom, Write},
    path::Path,
};

pub struct Log {
    pub name: &'static str,
    pub text: String,
}

pub struct Finding {
    pub source: &'static str,
    pub line: String,
    pub reason: &'static str,
    pub advice: &'static str,
    signature: &'static str,
}

pub struct Report {
    pub logs: Vec<Log>,
    pub findings: Vec<Finding>,
}

struct Rule {
    signature: &'static str,
    reason: &'static str,
    advice: &'static str,
}

const RULES: &[Rule] = &[
    Rule {
        signature: "exception_access_violation",
        reason: "JVM 或本机库崩溃",
        advice: "看错误报告里的 Problematic frame，通常是显卡驱动、Java 或本机库的问题。原始报告留着排查。",
    },
    Rule {
        signature: "mixin apply failed",
        reason: "模组 Mixin 注入失败",
        advice: "看崩溃报告里的模组名和第一个 Caused by，核对模组、加载器和游戏版本，再更新或禁用。",
    },
    Rule {
        signature: "outofmemoryerror",
        reason: "Java 内存不足",
        advice: "关掉吃内存的程序，把内存调高一点，别超过机器总量。",
    },
    Rule {
        signature: "could not reserve enough space",
        reason: "Java 无法预留所需内存",
        advice: "把内存调低，确认 Java 是 64 位、系统还有余量。",
    },
    Rule {
        signature: "unsupportedclassversionerror",
        reason: "Java 版本可能过低",
        advice: "给这个版本换个兼容的 Java，开自动选择再试。",
    },
    Rule {
        signature: "incompatible mods found",
        reason: "模组或加载器不兼容",
        advice: "看日志里点到的模组和依赖，更新或删掉不兼容的。",
    },
    Rule {
        signature: "mod resolution encountered an incompatible mod set",
        reason: "模组依赖不兼容",
        advice: "缺哪个依赖就装哪个，或者把模组版本调一致。",
    },
    Rule {
        signature: "noclassdeffounderror",
        reason: "类或模组依赖缺失，也可能由其他错误引起",
        advice: "先看上面最近的 Caused by，确认缺哪个依赖、版本对不对，再试一次修复。",
    },
    Rule {
        signature: "glfw error",
        reason: "图形初始化可能失败",
        advice: "更新显卡驱动，确认 OpenGL 版本够用；虚拟机里还要开 3D 加速。",
    },
    Rule {
        signature: "accessdeniedexception",
        reason: "文件访问被拒绝",
        advice: "看游戏目录的权限、有没有被别的程序占用、杀毒软件拦没拦。",
    },
    Rule {
        signature: "connection timed out",
        reason: "网络连接超时",
        advice: "看看网络、代理和目标服务通不通，再试。",
    },
];

fn tail(path: &Path) -> std::io::Result<String> {
    let mut file = fs::File::open(path)?;
    let len = file.metadata()?.len();
    file.seek(SeekFrom::Start(len.saturating_sub(65536)))?;
    let mut bytes = Vec::new();
    file.take(65536).read_to_end(&mut bytes)?;
    Ok(String::from_utf8_lossy(&bytes).into_owned())
}

impl Report {
    pub fn load(launch: &Path) -> std::io::Result<Self> {
        let session =
            nscl::minecraft::session::LaunchSession::logs(launch).map_err(std::io::Error::other)?;
        let is_session = session.is_some();
        let mut logs = if let Some(logs) = session {
            logs.into_iter()
                .map(|l| Log {
                    name: l.kind.label(),
                    text: l.text,
                })
                .collect()
        } else {
            vec![Log {
                name: "启动日志",
                text: tail(launch)?,
            }]
        };
        if !is_session
            && let Some(parent) = launch.parent()
            && let Ok(text) = tail(&parent.join("latest.log"))
        {
            logs.push(Log {
                name: "游戏日志 latest.log（可能来自上次运行）",
                text,
            });
        }
        let mut findings = Vec::new();
        for log in &logs {
            // A legacy latest.log is viewable, but cannot establish this run's cause.
            if log.name.contains("可能来自上次运行") {
                continue;
            }
            for rule in RULES {
                if let Some(line) = log
                    .text
                    .lines()
                    .rev()
                    .find(|line| line.to_ascii_lowercase().contains(rule.signature))
                {
                    findings.push(Finding {
                        source: log.name,
                        line: line.chars().take(600).collect(),
                        reason: rule.reason,
                        advice: rule.advice,
                        signature: rule.signature,
                    });
                }
            }
        }
        Ok(Self { logs, findings })
    }

    pub fn export(&self, path: &Path) -> Result<(), String> {
        let file = fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(path)
            .map_err(|e| format!("无法创建诊断包（请选择不存在的文件）：{e}"))?;
        let result = (|| -> Result<(), String> {
            let mut zip = zip::ZipWriter::new(file);
            zip.start_file("report.txt", zip::write::SimpleFileOptions::default())
                .map_err(|e| e.to_string())?;
            writeln!(zip, "NSCL 脱敏诊断包\n仅包含固定错误特征和建议，不包含原始日志或用户信息。\n每份日志仅分析末尾 64 KiB；旧版日志中的上次运行内容不参与诊断。\n诊断仅供参考。\n")
                .map_err(|e| e.to_string())?;
            writeln!(
                zip,
                "启动器：{}\n系统：{} / {}\n构建：{}\n",
                env!("CARGO_PKG_VERSION"),
                std::env::consts::OS,
                std::env::consts::ARCH,
                if cfg!(debug_assertions) {
                    "debug"
                } else {
                    "release"
                },
            )
            .map_err(|e| e.to_string())?;
            if self.findings.is_empty() {
                writeln!(zip, "未识别出已知错误特征，请查看原始日志。")
                    .map_err(|e| e.to_string())?;
            }
            for finding in &self.findings {
                writeln!(
                    zip,
                    "来源：{}\n错误特征：{}\n可能原因：{}\n处理建议：{}\n",
                    finding.source, finding.signature, finding.reason, finding.advice
                )
                .map_err(|e| e.to_string())?;
            }
            zip.finish().map_err(|e| e.to_string())?;
            Ok(())
        })();
        if result.is_err() {
            let _ = fs::remove_file(path);
        }
        result.map_err(|e| format!("导出诊断包失败：{e}"))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn fixture() -> tempfile::TempDir {
        let parent = Path::new(env!("CARGO_MANIFEST_DIR")).join("target/test-work");
        fs::create_dir_all(&parent).unwrap();
        tempfile::tempdir_in(parent).unwrap()
    }
    #[test]
    fn diagnosis_uses_log_evidence_and_export_never_contains_original_secrets() {
        let root = fixture();
        let launch = root.path().join("nscl-launch.log");
        fs::write(
            &launch,
            "C:\\Users\\PrivateName token=secret123 java.lang.OutOfMemoryError: secret123\n",
        )
        .unwrap();
        fs::write(
            root.path().join("latest.log"),
            "user@example.com UnsupportedClassVersionError session=secret456\n",
        )
        .unwrap();
        let report = Report::load(&launch).unwrap();
        assert_eq!(report.findings.len(), 1);
        assert!(
            report
                .findings
                .iter()
                .any(|f| f.line.contains("OutOfMemoryError") && f.source == "启动日志")
        );
        let path = root.path().join("diagnostics.zip");
        report.export(&path).unwrap();
        let mut archive = zip::ZipArchive::new(fs::File::open(&path).unwrap()).unwrap();
        let mut exported = String::new();
        archive
            .by_name("report.txt")
            .unwrap()
            .read_to_string(&mut exported)
            .unwrap();
        assert!(exported.contains("outofmemoryerror"));
        assert!(!exported.contains("unsupportedclassversionerror"));
        for secret in ["PrivateName", "secret123", "secret456", "user@example.com"] {
            assert!(!exported.contains(secret));
        }
        drop(archive);
        assert!(report.export(&path).is_err());
        assert!(zip::ZipArchive::new(fs::File::open(&path).unwrap()).is_ok());
    }

    #[test]
    fn no_known_error_is_reported_as_unknown() {
        let root = fixture();
        let launch = root.path().join("nscl-launch.log");
        fs::write(&launch, "普通输出\n").unwrap();
        let report = Report::load(&launch).unwrap();
        assert!(report.findings.is_empty());
        let path = root.path().join("report.zip");
        report.export(&path).unwrap();
        let mut archive = zip::ZipArchive::new(fs::File::open(path).unwrap()).unwrap();
        let mut text = String::new();
        archive
            .by_name("report.txt")
            .unwrap()
            .read_to_string(&mut text)
            .unwrap();
        assert!(text.contains("已知错误特征"));
    }

    #[test]
    fn current_session_includes_crash_and_jvm_evidence_but_excludes_stale_log() {
        let root = fixture();
        fs::create_dir_all(root.path().join("logs")).unwrap();
        fs::write(
            root.path().join("logs/latest.log"),
            "Old OutOfMemoryError secret",
        )
        .unwrap();
        let session = nscl::minecraft::session::LaunchSession::begin(root.path()).unwrap();
        fs::write(session.log_path(), "new run").unwrap();
        fs::create_dir_all(root.path().join("crash-reports")).unwrap();
        fs::write(
            root.path().join("crash-reports/crash-new.txt"),
            "Mixin apply failed for private.mod",
        )
        .unwrap();
        fs::write(
            root.path().join("hs_err_pid1.log"),
            "EXCEPTION_ACCESS_VIOLATION private-path",
        )
        .unwrap();
        session.finish().unwrap();
        let report = Report::load(&session.log_path()).unwrap();
        assert_eq!(report.findings.len(), 2);
        assert!(report.findings.iter().any(|f| f.source == "本次崩溃报告"));
        assert!(report.findings.iter().any(|f| f.source == "JVM 错误日志"));
        assert!(!report.findings.iter().any(|f| f.reason == "Java 内存不足"));
        report.export(&root.path().join("safe.zip")).unwrap();
    }
}
