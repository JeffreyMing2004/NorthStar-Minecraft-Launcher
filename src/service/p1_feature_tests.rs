use super::*;
use crate::instances::Instance;
use std::{
    fs,
    time::{Duration, Instant},
};

fn finish(app: &mut crate::app::NsclApp) {
    let until = Instant::now() + Duration::from_secs(20);
    while app.service.busy() && Instant::now() < until {
        app.service.poll(&app.settings);
        std::thread::sleep(Duration::from_millis(10));
    }
    assert!(!app.service.busy());
    assert!(app.service.error.is_none(), "{:?}", app.service.error);
}

#[test]
fn automatic_backup_uses_launched_directory_after_settings_change() {
    let (root, mut app, ctx) = tests::fixture();
    let instance = Instance {
        id: "backup-game".into(),
        name: "Backup game".into(),
        version_id: "test".into(),
        ..Default::default()
    };
    crate::instances::save(root.path(), &instance).unwrap();
    let file = instance
        .game_directory(root.path())
        .unwrap()
        .join("saves/world/level.dat");
    fs::create_dir_all(file.parent().unwrap()).unwrap();
    fs::write(&file, "original game").unwrap();
    let destination = root.path().join("backups");
    app.service.launch_backup = Some(backup::Automatic {
        root: root.path().into(),
        instance: instance.clone(),
        destination: destination.clone(),
        policy: crate::instances::backup::Policy {
            enabled: true,
            ..Default::default()
        },
    });
    app.service.game = Some((42, "game.log".into()));
    app.settings.game_directory = root
        .path()
        .join("other-root")
        .to_string_lossy()
        .into_owned();
    app.service.sender.send(Event::GameExited(Ok(0))).unwrap();
    app.service.poll(&app.settings);
    app.service.run_queue(&app.settings, &ctx);
    assert!(app.service.busy());
    finish(&mut app);
    let saved = crate::instances::backup::list(&destination, &instance).unwrap();
    assert_eq!(saved.len(), 1);
    assert!(saved[0].automatic);
    assert_eq!(
        fs::read_to_string(
            destination
                .join(&saved[0].id)
                .join("data/saves/world/level.dat")
        )
        .unwrap(),
        "original game"
    );
}

#[test]
fn download_page_plan_survives_restart_and_installs_mods_into_its_target() {
    use crate::content::{ContentKind, ModPlan, Registry, Target};
    use sha1::{Digest, Sha1};
    let (root, mut app, ctx) = tests::fixture();
    let loader = LoaderVersion {
        minecraft: "test".into(),
        kind: LoaderKind::Fabric,
        version: "0.16.0".into(),
        stable: true,
    };
    let id = loader.id().unwrap();
    let version_dir = root.path().join("versions").join(&id);
    fs::create_dir_all(&version_dir).unwrap();
    fs::write(version_dir.join(format!("{id}.json")), "{}").unwrap();
    store::write_json(
        &version_dir.join("nscl-instance.json"),
        &InstalledVersion {
            external: false,
            id: id.clone(),
            kind: "fabric".into(),
            java_major: 17,
            platform: String::new(),
            metadata_sha1: String::new(),
            loader: Some(loader),
            extra_files: vec![],
        },
    )
    .unwrap();
    let instance = crate::instances::create(root.path(), &id, "Install target").unwrap();
    let unrelated = crate::instances::create(root.path(), &id, "Unrelated").unwrap();
    app.service.refresh(&app.settings);
    app.service.selected = unrelated.id.clone();
    let target = Target::from_instance(root.path(), &instance).unwrap();
    let d = Downloader::new(
        Default::default(),
        Arc::new(AtomicBool::new(false)),
        Arc::new(|_| {}),
    )
    .unwrap();
    let mut versions = Vec::new();
    for name in ["dependency", "main"] {
        let bytes = format!("{name} jar");
        let hash = format!("{:x}", Sha1::digest(bytes.as_bytes()));
        let version: crate::content::ContentVersion = serde_json::from_value(serde_json::json!({
            "id":name,"project_id":name,"name":name,"version_number":"1","version_type":"release","date_published":"",
            "game_versions":["test"],"loaders":["fabric"],
            "dependencies":if name == "main" { serde_json::json!([{"project_id":"dependency","version_id":"dependency","dependency_type":"required"}]) } else { serde_json::json!([]) },
            "files":[{"filename":format!("{name}.jar"),"url":"","hashes":{"sha1":hash},"size":bytes.len()}]
        })).unwrap();
        let local = root.path().join(format!("{name}.jar"));
        fs::write(&local, bytes).unwrap();
        crate::content::provide_manual(root.path(), &version, &local, &d).unwrap();
        versions.push(version);
    }
    let plan: ModPlan = serde_json::from_value(serde_json::json!({"target":target,"versions":versions,"warnings":[],"manual_files":[],"previous":Registry::default()})).unwrap();
    app.service.content.mode = content::ContentMode::DownloadInstance;
    app.service.content.kind = ContentKind::Mod;
    app.service.content.target = instance.id.clone();
    app.service.content.plan = Some(ContentPlan::Mod(plan));
    app.category = 2;
    tests::frame(&ctx, &mut app, egui::vec2(1116.0, 720.0), vec![]).drop_without_applying_deltas();
    let output = tests::frame(&ctx, &mut app, egui::vec2(1116.0, 720.0), vec![]);
    tests::text_rect(&output, "安装模组及依赖");
    tests::text_rect(&output, "加入安装队列");
    output.drop_without_applying_deltas();
    assert_eq!(app.service.content.target, instance.id);
    app.service.content_enqueue(&app.settings);
    assert_eq!(app.service.queue.items.len(), 1);
    app.service = GameService::new(&app.settings);
    assert!(!app.service.queue.enabled);
    app.service.queue.enabled = true;
    app.service.run_queue(&app.settings, &ctx);
    finish(&mut app);
    assert!(app.service.queue.items[0].state == crate::download_tasks::State::Complete);
    for name in ["dependency", "main"] {
        assert!(
            instance
                .game_directory(root.path())
                .unwrap()
                .join(format!("mods/{name}.jar"))
                .is_file()
        );
        assert!(
            !unrelated
                .game_directory(root.path())
                .unwrap()
                .join(format!("mods/{name}.jar"))
                .exists()
        );
    }
}

#[test]
fn cancellation_and_manual_files_never_mark_a_task_complete() {
    let (_root, mut app, _ctx) = tests::fixture();
    for manual in [false, true] {
        app.service
            .queue
            .enqueue_operation(crate::download_tasks::Operation::Java { major: 17 }, true)
            .unwrap();
        app.service.begin(Task::Content);
        let event = if manual {
            content::ContentEvent::ManualRequired(vec![])
        } else {
            app.service.cancel();
            content::ContentEvent::Search(Default::default())
        };
        app.service.sender.send(Event::Content(event)).unwrap();
        app.service.poll(&app.settings);
        assert!(
            app.service.queue.items.last().unwrap().state
                == if manual {
                    crate::download_tasks::State::Failed
                } else {
                    crate::download_tasks::State::Cancelled
                }
        );
        assert!(app.service.queue.active.is_none());
    }
}
