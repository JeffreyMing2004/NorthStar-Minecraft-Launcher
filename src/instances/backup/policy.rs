use super::*;

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(default)]
pub struct Policy {
    pub enabled: bool,
    pub keep_count: usize,
    pub max_mib: u64,
}

impl Default for Policy {
    fn default() -> Self {
        Self {
            enabled: false,
            keep_count: 10,
            max_mib: 4096,
        }
    }
}

impl Policy {
    pub fn validate(&self) -> Result<()> {
        if !(1..=1000).contains(&self.keep_count) || !(64..=1_048_576).contains(&self.max_mib) {
            return Err("自动备份应保留 1–1000 份，总容量为 64–1048576 MiB。".into());
        }
        Ok(())
    }
}

pub fn create_automatic(
    root: &Path,
    instance: &Instance,
    destination: &Path,
    policy: &Policy,
    d: &Downloader,
) -> Result<Option<Snapshot>> {
    policy.validate()?;
    let saves = checked(&instance.game_directory(root)?.join("saves"))?;
    if !saves.is_dir() || fs::read_dir(&saves).map_err(io)?.next().is_none() {
        return Ok(None);
    }
    let snapshot = create_selected(
        root,
        instance,
        destination,
        SnapshotOptions {
            scope: Scope::Saves,
            automatic: true,
            ..Default::default()
        },
        &[],
        d,
    )?;
    prune_automatic(root, instance, destination, policy, d)?;
    Ok(Some(snapshot))
}

pub fn set_pinned(
    root: &Path,
    instance: &Instance,
    destination: &Path,
    id: &str,
    pinned: bool,
) -> Result<()> {
    let mut snapshot = load(destination, id)?;
    if snapshot.instance.id != instance.id || snapshot.source != source(root, instance)? {
        return Err("备份属于其他实例或游戏目录。".into());
    }
    snapshot.pinned = pinned;
    crate::store::write_json(
        &item(destination, &format!("{id}/snapshot.json"))?,
        &snapshot,
    )
}

/// Apply limits only to automatic snapshots of this exact game directory.
/// Keep the newest backup even when it alone exceeds the capacity limit.
pub fn prune_automatic(
    root: &Path,
    instance: &Instance,
    destination: &Path,
    policy: &Policy,
    d: &Downloader,
) -> Result<usize> {
    policy.validate()?;
    let source = source(root, instance)?;
    let snapshots: Vec<_> = list(destination, instance)?
        .into_iter()
        .filter(|s| s.automatic && !s.recovery && s.source == source)
        .collect();
    let mut count = snapshots.len();
    let mut bytes: u64 = snapshots.iter().map(|s| s.bytes).sum();
    let limit = policy.max_mib * 1024 * 1024;
    let mut removed = 0;
    for snapshot in snapshots.iter().skip(1).rev() {
        if count <= policy.keep_count && bytes <= limit {
            break;
        }
        if snapshot.pinned {
            continue;
        }
        d.check_cancelled()?;
        let directory = item(destination, &snapshot.id)?;
        let mut pending = vec![directory.clone()];
        while let Some(path) = pending.pop() {
            checked(&path)?;
            if fs::symlink_metadata(&path).map_err(io)?.is_dir() {
                for entry in fs::read_dir(&path).map_err(io)? {
                    pending.push(entry.map_err(io)?.path());
                }
            }
        }
        fs::remove_dir_all(directory).map_err(io)?;
        count -= 1;
        bytes = bytes.saturating_sub(snapshot.bytes);
        removed += 1;
    }
    Ok(removed)
}
