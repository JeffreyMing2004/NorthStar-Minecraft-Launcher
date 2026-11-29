use super::*;

#[test]
fn saved_pack_plan_revalidates_and_retries_without_a_duplicate_instance() {
    let root = temporary();
    let server = Server::new();
    vanilla(&server);
    let path = root.path().join("pack.mrpack");
    let index = json!({"formatVersion":1,"game":"minecraft","versionId":"1.0","name":"Queue pack","dependencies":{"minecraft":"test-1"},"files":[]});
    fs::write(
        &path,
        archive(&[("modrinth.index.json", serde_json::to_vec(&index).unwrap())]),
    )
    .unwrap();
    let plan = inspect_pack(root.path(), &path).unwrap();
    let encoded = serde_json::to_vec(&plan).unwrap();
    let saved: PackPlan = serde_json::from_slice(&encoded).unwrap();
    let restored = saved.revalidate(root.path(), &server.downloader()).unwrap();
    let id = "pack-recoverable";
    let first = install_pack_with_id(
        root.path(),
        &restored,
        &Default::default(),
        &server.downloader(),
        id,
    )
    .unwrap();
    let second = install_pack_with_id(
        root.path(),
        &restored,
        &Default::default(),
        &server.downloader(),
        id,
    )
    .unwrap();
    assert_eq!(first, second);
    assert_eq!(
        instances::list(root.path())
            .iter()
            .filter(|i| i.id.starts_with("pack-"))
            .count(),
        1
    );
    let mut changed = restored;
    changed.include_optional = true;
    assert!(
        install_pack_with_id(
            root.path(),
            &changed,
            &Default::default(),
            &server.downloader(),
            id
        )
        .is_err()
    );
}

#[test]
fn pack_cannot_supply_its_own_completion_receipt() {
    let root = temporary();
    let index = json!({"formatVersion":1,"game":"minecraft","versionId":"1.0","name":"Bad pack","dependencies":{"minecraft":"test-1"},"files":[]});
    let path = root.path().join("pack.mrpack");
    fs::write(
        &path,
        archive(&[
            ("modrinth.index.json", serde_json::to_vec(&index).unwrap()),
            ("overrides/.nscl-install-receipt.json", b"{}".to_vec()),
        ]),
    )
    .unwrap();
    assert!(inspect_pack(root.path(), &path).is_err());
}
