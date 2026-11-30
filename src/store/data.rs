use std::{
    fs,
    path::{Path, PathBuf},
    sync::OnceLock,
};

const DIRECTORIES: [&str; 7] = [
    "cache",
    "logs",
    "java",
    "tools",
    "backups",
    "downloads",
    "relay-data",
];

/// All launcher-owned files live beside the executable in one portable folder.
pub fn data_directory() -> PathBuf {
    super::launcher_directory().join("NSCL")
}

pub(super) fn legacy_directories() -> Vec<PathBuf> {
    let portable = super::launcher_directory();
    if cfg!(debug_assertions) {
        return vec![portable];
    }
    let installed = std::env::var_os("LOCALAPPDATA")
        .map(PathBuf::from)
        .map(|base| base.join(super::APP_IDENTIFIER));
    let mut directories = vec![portable];
    if let Some(installed) = installed
        && !directories.contains(&installed)
    {
        directories.insert(0, installed);
    }
    directories
}

pub fn initialize_data_directory() -> Result<(), String> {
    static INITIALIZED: OnceLock<Result<(), String>> = OnceLock::new();
    INITIALIZED
        .get_or_init(|| {
            let destination = data_directory();
            for source in legacy_directories() {
                migrate(&source, &destination)?;
            }
            Ok(())
        })
        .clone()
}

fn migrate(source: &Path, destination: &Path) -> Result<(), String> {
    let result = (|| {
        crate::instances::reject_link(source).map_err(std::io::Error::other)?;
        crate::instances::reject_link(destination).map_err(std::io::Error::other)?;
        fs::create_dir_all(destination)?;
        for (old, new) in [
            ("nscl-settings.json", "nscl-settings.json"),
            ("settings.json", "nscl-settings.json"),
            ("nscl-accounts.json", "nscl-accounts.json"),
        ] {
            // Only the installed data folder used the generic settings.json name.
            if old == "settings.json" && source == super::launcher_directory() {
                continue;
            }
            move_entry(&source.join(old), &destination.join(new), destination)?;
        }
        for name in DIRECTORIES {
            if name == "logs" {
                let logs = source.join(name);
                crate::instances::reject_link(&logs).map_err(std::io::Error::other)?;
                crate::instances::reject_link(&destination.join(name))
                    .map_err(std::io::Error::other)?;
                fs::create_dir_all(destination.join(name))?;
                move_entry(
                    &logs.join("nscl-startup.log"),
                    &destination.join("logs/nscl-startup.log"),
                    destination,
                )?;
                // Minecraft may share this logs folder. Leave its files in place.
                if logs.is_dir() && fs::read_dir(&logs)?.next().is_none() {
                    fs::remove_dir(logs)?;
                }
            } else {
                move_entry(&source.join(name), &destination.join(name), destination)?;
            }
        }
        Ok::<_, std::io::Error>(())
    })();
    result.map_err(|error| format!("无法迁移启动器数据（{}）：{error}", source.display()))
}

fn move_entry(source: &Path, destination: &Path, data: &Path) -> std::io::Result<()> {
    let metadata = match fs::symlink_metadata(source) {
        Ok(metadata) => metadata,
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => return Ok(()),
        Err(error) => return Err(error),
    };
    // Do not traverse junctions or symbolic links during automatic migration.
    crate::instances::reject_link(source).map_err(std::io::Error::other)?;
    crate::instances::reject_link(destination).map_err(std::io::Error::other)?;
    if metadata.is_dir() {
        fs::create_dir_all(destination)?;
        for entry in fs::read_dir(source)? {
            let entry = entry?;
            move_entry(&entry.path(), &destination.join(entry.file_name()), data)?;
        }
        return fs::remove_dir(source);
    }
    let destination = if destination.exists() {
        // Keep the current file, and retain the old copy inside NSCL as well.
        let legacy = data.join("legacy");
        crate::instances::reject_link(&legacy).map_err(std::io::Error::other)?;
        fs::create_dir_all(&legacy)?;
        legacy.join(format!(
            "{}-{}",
            uuid::Uuid::new_v4().simple(),
            source.file_name().unwrap_or_default().to_string_lossy()
        ))
    } else {
        destination.to_path_buf()
    };
    if fs::rename(source, &destination).is_ok() {
        return Ok(());
    }
    // Installed data can be on another drive. Publish only a complete copy.
    let temporary = destination.with_extension(format!("{}.tmp", uuid::Uuid::new_v4().simple()));
    let result = (|| {
        let mut input = fs::File::open(source)?;
        let mut output = fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&temporary)?;
        std::io::copy(&mut input, &mut output)?;
        output.sync_all()?;
        drop(output);
        fs::rename(&temporary, &destination)?;
        fs::remove_file(source)
    })();
    if result.is_err() {
        let _ = fs::remove_file(temporary);
    }
    result
}

pub(crate) fn relocated_path(value: &str) -> String {
    if value.is_empty() || Path::new(value).exists() {
        return value.to_owned();
    }
    relocate(value, &legacy_directories(), &data_directory())
}

fn relocate(value: &str, sources: &[PathBuf], destination: &Path) -> String {
    let original = Path::new(value);
    if value.is_empty() || original.exists() {
        return value.to_owned();
    }
    for source in sources {
        if let Ok(relative) = original.strip_prefix(source)
            && relative
                .components()
                .next()
                .is_some_and(|part| DIRECTORIES.iter().any(|name| part.as_os_str() == *name))
        {
            let moved = destination.join(relative);
            if moved.exists() {
                return moved.to_string_lossy().into_owned();
            }
        }
    }
    value.to_owned()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn settings_and_account_paths_stay_inside_the_portable_data_folder() {
        let data = super::super::launcher_directory().join("NSCL");
        assert_eq!(data_directory(), data);
        assert_eq!(
            super::super::settings_path(),
            data.join("nscl-settings.json")
        );
        assert_eq!(
            crate::accounts::AccountList::path(),
            data.join("nscl-accounts.json")
        );
    }

    #[test]
    fn migration_moves_data_and_preserves_conflicts_and_game_files() {
        let root = tempfile::tempdir().unwrap();
        let source = root.path().join("old");
        let destination = root.path().join("NSCL");
        fs::create_dir_all(source.join("cache/skins")).unwrap();
        fs::create_dir_all(destination.join("cache/skins")).unwrap();
        fs::create_dir_all(source.join("logs")).unwrap();
        for (file, bytes) in [
            ("nscl-settings.json", "old settings"),
            ("nscl-accounts.json", "accounts"),
            ("cache/skins/player.png", "old skin"),
            ("cache/skins/other.png", "other skin"),
            ("logs/nscl-startup.log", "log"),
            ("logs/latest.log", "game log"),
            ("game.jar", "game"),
        ] {
            fs::write(source.join(file), bytes).unwrap();
        }
        fs::write(destination.join("nscl-settings.json"), "current settings").unwrap();
        fs::write(destination.join("cache/skins/player.png"), "current skin").unwrap();
        migrate(&source, &destination).unwrap();
        assert_eq!(
            fs::read_to_string(destination.join("nscl-settings.json")).unwrap(),
            "current settings"
        );
        assert_eq!(
            fs::read_to_string(destination.join("cache/skins/player.png")).unwrap(),
            "current skin"
        );
        assert_eq!(
            fs::read_to_string(destination.join("nscl-accounts.json")).unwrap(),
            "accounts"
        );
        assert!(destination.join("cache/skins/other.png").is_file());
        assert!(destination.join("logs/nscl-startup.log").is_file());
        assert_eq!(fs::read_dir(destination.join("legacy")).unwrap().count(), 2);
        assert_eq!(fs::read_dir(&source).unwrap().count(), 2);
        assert_eq!(
            fs::read_to_string(source.join("logs/latest.log")).unwrap(),
            "game log"
        );
        assert!(!destination.join("logs/latest.log").exists());
        assert!(source.join("game.jar").is_file());
        migrate(&source, &destination).unwrap();
        assert_eq!(fs::read_dir(destination.join("legacy")).unwrap().count(), 2);
    }

    #[test]
    fn installed_settings_and_explicit_runtime_paths_follow_the_migration() {
        let root = tempfile::tempdir().unwrap();
        let source = root.path().join("installed");
        let destination = root.path().join("NSCL");
        fs::create_dir_all(source.join("java/jre/bin")).unwrap();
        fs::write(source.join("settings.json"), "settings").unwrap();
        let java = source.join("java/jre/bin/java.exe");
        fs::write(&java, "java").unwrap();
        migrate(&source, &destination).unwrap();
        assert!(destination.join("nscl-settings.json").is_file());
        assert_eq!(
            relocate(
                &java.to_string_lossy(),
                std::slice::from_ref(&source),
                &destination
            ),
            destination.join("java/jre/bin/java.exe").to_string_lossy()
        );
        assert!(!source.join("settings.json").exists());
        assert!(!source.join("java").exists());
    }
}
