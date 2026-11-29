use super::*;

#[test]
fn world_restore_only_replaces_the_selected_world_and_has_its_own_recovery() {
    let (root, instance, d) = fixture(Isolation::Isolated);
    let game = instance.game_directory(root.path()).unwrap();
    let destination = root.path().join("backups");
    write(&game, "saves/one/level.dat", "one-original");
    write(&game, "saves/two/level.dat", "two-original");
    let snapshot = create_world(root.path(), &instance, &destination, "one", &d).unwrap();
    write(&game, "saves/one/level.dat", "one-new");
    write(&game, "saves/two/level.dat", "two-new");
    restore(root.path(), &instance, &destination, &snapshot.id, &d).unwrap();
    assert_eq!(
        fs::read_to_string(game.join("saves/one/level.dat")).unwrap(),
        "one-original"
    );
    assert_eq!(
        fs::read_to_string(game.join("saves/two/level.dat")).unwrap(),
        "two-new"
    );
    let recovery = list(&destination, &instance)
        .unwrap()
        .into_iter()
        .find(|s| s.recovery)
        .unwrap();
    assert_eq!(recovery.world.as_deref(), Some("one"));
    restore(root.path(), &instance, &destination, &recovery.id, &d).unwrap();
    assert_eq!(
        fs::read_to_string(game.join("saves/one/level.dat")).unwrap(),
        "one-new"
    );
    assert!(create_world(root.path(), &instance, &destination, "../config", &d).is_err());
}

#[test]
fn automatic_retention_keeps_manual_pinned_latest_and_other_sources() {
    let (root, instance, d) = fixture(Isolation::Isolated);
    let game = instance.game_directory(root.path()).unwrap();
    let destination = root.path().join("backups");
    write(&game, "saves/one/level.dat", "world");
    let policy = Policy {
        enabled: true,
        keep_count: 10,
        max_mib: 64,
    };
    let manual = create(
        root.path(),
        &instance,
        &destination,
        Scope::Saves,
        false,
        &d,
    )
    .unwrap();
    let pinned = create_automatic(root.path(), &instance, &destination, &policy, &d)
        .unwrap()
        .unwrap();
    set_pinned(root.path(), &instance, &destination, &pinned.id, true).unwrap();
    let oldest = create_automatic(root.path(), &instance, &destination, &policy, &d)
        .unwrap()
        .unwrap();
    let (other_root, other_instance, _) = fixture(Isolation::Isolated);
    write(
        &other_instance.game_directory(other_root.path()).unwrap(),
        "saves/other/level.dat",
        "other",
    );
    let other = create_automatic(
        other_root.path(),
        &other_instance,
        &destination,
        &policy,
        &d,
    )
    .unwrap()
    .unwrap();
    let newest = create_automatic(
        root.path(),
        &instance,
        &destination,
        &Policy {
            keep_count: 1,
            ..policy
        },
        &d,
    )
    .unwrap()
    .unwrap();
    for id in [&manual.id, &pinned.id, &other.id, &newest.id] {
        assert!(destination.join(id).is_dir(), "{id}");
    }
    assert!(!destination.join(oldest.id).exists());
    assert!(set_pinned(root.path(), &instance, &destination, &other.id, true).is_err());
}

#[test]
fn empty_saves_and_invalid_retention_do_not_create_snapshots() {
    let (root, instance, d) = fixture(Isolation::Isolated);
    let destination = root.path().join("backups");
    assert!(
        create_automatic(
            root.path(),
            &instance,
            &destination,
            &Default::default(),
            &d
        )
        .unwrap()
        .is_none()
    );
    assert!(
        create_automatic(
            root.path(),
            &instance,
            &destination,
            &Policy {
                keep_count: 0,
                ..Default::default()
            },
            &d
        )
        .is_err()
    );
    assert!(!destination.exists());
}
