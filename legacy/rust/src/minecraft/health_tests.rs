use super::*;

#[test]
fn repair_restores_corrupt_runtime_and_metadata_without_changing_game_content() {
    let f = Fixture::new();
    let d = f.server.downloader();
    install(&f.root, &f.entry, &d).unwrap();
    let instance =
        crate::instances::ensure_default(&f.root, &f.entry.id, Default::default()).unwrap();
    let game = instance.game_directory(&f.root).unwrap();
    fs::create_dir_all(game.join("saves/world")).unwrap();
    fs::write(game.join("saves/world/level.dat"), "original world").unwrap();
    fs::create_dir_all(game.join("config")).unwrap();
    fs::write(game.join("config/settings.txt"), "user options").unwrap();
    let settings = crate::store::Settings::default();
    for path in [
        "versions/test-1/test-1.jar",
        "versions/test-1/test-1.json",
        "assets/indexes/test-assets.json",
    ] {
        fs::write(f.root.join(path), "corrupt").unwrap();
        let mut report = health::inspect(&f.root, &instance, &settings, &d).unwrap();
        assert!(report.plan.repair_runtime);
        // This fixture exercises runtime repair independently of local Java discovery.
        report.plan.java_major = None;
        let result = health::repair(&report.plan, &settings, &d).unwrap();
        assert!(!result.plan.repair_runtime);
        assert_eq!(
            fs::read_to_string(game.join("saves/world/level.dat")).unwrap(),
            "original world"
        );
        assert_eq!(
            fs::read_to_string(game.join("config/settings.txt")).unwrap(),
            "user options"
        );
    }
}

#[test]
fn repair_rejects_a_changed_instance_before_downloading() {
    let f = Fixture::new();
    let d = f.server.downloader();
    install(&f.root, &f.entry, &d).unwrap();
    let mut instance =
        crate::instances::ensure_default(&f.root, &f.entry.id, Default::default()).unwrap();
    let report = health::inspect(&f.root, &instance, &Default::default(), &d).unwrap();
    instance.name = "Changed instance".into();
    crate::instances::save(&f.root, &instance).unwrap();
    let before = f.server.requests.load(Ordering::Relaxed);
    assert!(
        health::repair(&report.plan, &Default::default(), &d)
            .err()
            .unwrap()
            .contains("实例设置已变化")
    );
    assert_eq!(f.server.requests.load(Ordering::Relaxed), before);
}

#[test]
fn repair_keeps_the_exact_loader_version() {
    let f = Fixture::new();
    let d = f.server.downloader();
    let loader = LoaderVersion {
        minecraft: f.entry.id.clone(),
        kind: LoaderKind::Fabric,
        version: "0.16.0".into(),
        stable: true,
    };
    f.server.put("/fabric-meta/v2/versions/loader/test-1/0.16.0/profile/json", serde_json::to_vec(&json!({"id":"fabric","inheritsFrom":"test-1","mainClass":"test.FabricMain","libraries":[]})).unwrap());
    let version = install_loader(&f.root, &f.entry, &loader, "", &d).unwrap();
    let instance =
        crate::instances::ensure_default(&f.root, &version.id, Default::default()).unwrap();
    fs::write(
        f.root
            .join("versions")
            .join(&version.id)
            .join(format!("{}.json", version.id)),
        "corrupt",
    )
    .unwrap();
    let mut report = health::inspect(&f.root, &instance, &Default::default(), &d).unwrap();
    report.plan.java_major = None;
    let result = health::repair(&report.plan, &Default::default(), &d).unwrap();
    assert!(!result.plan.repair_runtime);
    let repaired = installed_versions(&f.root)
        .into_iter()
        .find(|v| v.id == version.id)
        .unwrap();
    assert_eq!(repaired.loader, Some(loader));
}
