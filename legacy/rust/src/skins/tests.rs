use super::*;

#[test]
fn offline_preview_profiles_are_separate_and_do_not_accept_microsoft_accounts() {
    let parent = Path::new(env!("CARGO_MANIFEST_DIR")).join("target/test-work");
    std::fs::create_dir_all(&parent).unwrap();
    let root = tempfile::tempdir_in(parent).unwrap();
    let name = format!("Skin{}", &uuid::Uuid::new_v4().simple().to_string()[..8]);
    let account = crate::accounts::Account::offline(&name).unwrap();
    let other = crate::accounts::Account::offline(&format!(
        "Other{}",
        &uuid::Uuid::new_v4().simple().to_string()[..8]
    ))
    .unwrap();
    let path = root.path().join("skin.png");
    image::RgbaImage::from_pixel(64, 64, image::Rgba([20, 40, 60, 255]))
        .save(&path)
        .unwrap();
    save_local(&account, &path, Model::Slim).unwrap();
    let loaded = load_local(&account).unwrap().unwrap();
    assert_eq!(loaded.model, Model::Slim);
    assert_eq!(loaded.pixels.get_pixel(0, 0).0, [20, 40, 60, 255]);
    assert!(load_local(&other).unwrap().is_none());
    let mut online = account.clone();
    online.kind = crate::accounts::AccountKind::Microsoft;
    assert!(save_local(&online, &path, Model::Classic).is_err());
    remove_local(&account).unwrap();
    assert!(load_local(&account).unwrap().is_none());
}
use crate::accounts::{Account, RefreshCredential};

#[test]
fn default_is_embedded_classic_steve_with_transparent_outer_layer() {
    let skin = default_skin();
    assert_eq!(skin.model, Model::Classic);
    assert_eq!(skin.pixels.dimensions(), (64, 64));
    let shirt = skin.pixels.get_pixel(22, 23).0;
    assert!(shirt[1] > shirt[0] && shirt[2] > shirt[0]);
    assert_eq!(skin.pixels.get_pixel(10, 10).0[3], 255);
    assert_eq!(skin.pixels.get_pixel(40, 8).0[3], 0);
}

fn bytes(width: u32, height: u32) -> Vec<u8> {
    let pixels = RgbaImage::from_pixel(width, height, image::Rgba([20, 60, 100, 255]));
    let mut data = Cursor::new(Vec::new());
    pixels.write_to(&mut data, ImageFormat::Png).unwrap();
    data.into_inner()
}
fn session() -> Session {
    Session {
        account: Account {
            external: None,
            kind: crate::accounts::AccountKind::Microsoft,
            id: "0123456789abcdef0123456789abcdef".into(),
            name: "Test".into(),
            xuid: "1".into(),
            client_id: crate::accounts::DEFAULT_CLIENT_ID.into(),
        },
        credential: RefreshCredential {
            client_id: crate::accounts::DEFAULT_CLIENT_ID.into(),
            refresh_token: "private-refresh".into(),
        },
        access_token: "private-access".into(),
        expires_at: u64::MAX,
    }
}

#[test]
fn validates_png_sizes_and_normalizes_legacy_limbs() {
    for size in [(64, 64), (64, 32)] {
        assert_eq!(
            png(&bytes(size.0, size.1), Model::Classic)
                .unwrap()
                .pixels
                .dimensions(),
            (64, 64)
        );
    }
    assert!(png(&bytes(64, 32), Model::Slim).is_err());
    for size in [(32, 32), (128, 128), (64, 16)] {
        assert!(png(&bytes(size.0, size.1), Model::Classic).is_err());
    }
    assert!(png(b"not png", Model::Classic).is_err());
    assert!(png(&vec![0; MAX_BYTES as usize + 1], Model::Classic).is_err());
    let legacy = png(&bytes(64, 32), Model::Classic).unwrap();
    assert_eq!(legacy.pixels.get_pixel(20, 52).0, [20, 60, 100, 255]);
    assert_eq!(legacy.pixels.get_pixel(40, 52).0, [20, 60, 100, 255]);
    assert_eq!(legacy.pixels.get_pixel(35, 4)[3], 0);
    assert_eq!(legacy.pixels.get_pixel(20, 36)[3], 0);
}

#[test]
fn gets_skin_without_leaking_token_to_texture_request_and_uploads_multipart() {
    let server = tiny_http::Server::http("127.0.0.1:0").unwrap();
    let base = format!("http://{}", server.server_addr());
    let mut client = SkinClient::new().unwrap();
    client.base = base.clone();
    let texture = bytes(64, 64);
    let profile=serde_json::json!({"id":session().account.id,"skins":[{"state":"ACTIVE","url":format!("{base}/texture"),"variant":"SLIM"}]}).to_string();
    let worker = std::thread::spawn(move || {
        for path in [
            "/minecraft/profile",
            "/texture",
            "/minecraft/profile",
            "/minecraft/profile/skins",
        ] {
            let mut request = server
                .recv_timeout(Duration::from_secs(5))
                .unwrap()
                .unwrap();
            assert_eq!(request.url(), path);
            let auth = request
                .headers()
                .iter()
                .find(|h| h.field.equiv("Authorization"));
            if path == "/texture" {
                assert!(auth.is_none());
            } else {
                assert_eq!(auth.unwrap().value.as_str(), "Bearer private-access");
            }
            if path.ends_with("/skins") {
                assert_eq!(request.method(), &tiny_http::Method::Post);
                let mut body = Vec::new();
                request.as_reader().read_to_end(&mut body).unwrap();
                let text = String::from_utf8_lossy(&body);
                assert!(text.contains("name=\"variant\""));
                assert!(text.contains("slim"));
                assert!(text.contains("filename=\"skin.png\""));
                assert!(body.windows(8).any(|w| w == b"\x89PNG\r\n\x1a\n"));
            }
            let response = if path == "/texture" {
                tiny_http::Response::from_data(texture.clone())
            } else {
                tiny_http::Response::from_string(&profile)
            };
            request.respond(response).unwrap();
        }
    });
    assert_eq!(client.current(&session()).unwrap().model, Model::Slim);
    client
        .upload(&session(), bytes(64, 64), Model::Slim)
        .unwrap();
    worker.join().unwrap();
}

#[test]
fn rejects_wrong_account_and_hides_sensitive_server_errors() {
    let server = tiny_http::Server::http("127.0.0.1:0").unwrap();
    let mut client = SkinClient::new().unwrap();
    client.base = format!("http://{}", server.server_addr());
    let worker = std::thread::spawn(move || {
        let request = server
            .recv_timeout(Duration::from_secs(5))
            .unwrap()
            .unwrap();
        request
            .respond(tiny_http::Response::from_string(
                "{\"id\":\"wrong\",\"skins\":[]}",
            ))
            .unwrap();
        let request = server
            .recv_timeout(Duration::from_secs(5))
            .unwrap()
            .unwrap();
        request
            .respond(
                tiny_http::Response::from_string("private-access private-refresh")
                    .with_status_code(403),
            )
            .unwrap();
    });
    assert!(
        client
            .upload(&session(), bytes(64, 64), Model::Classic)
            .unwrap_err()
            .contains("不一致")
    );
    let error = client.current(&session()).err().unwrap();
    assert!(error.contains("拒绝"));
    assert!(!error.contains("private"));
    worker.join().unwrap();
}

fn cape_profile(base: &str, active: Option<&str>) -> String {
    serde_json::json!({
        "id": session().account.id,
        "capes": [
            {"id":"first", "alias":"First Cape", "state":if active == Some("first") {"ACTIVE"} else {"INACTIVE"}, "url":format!("{base}/cape.png")},
            {"id":"second", "alias":"Second Cape", "state":if active == Some("second") {"ACTIVE"} else {"INACTIVE"}, "url":format!("{base}/cape.png")}
        ]
    }).to_string()
}

#[test]
fn lists_all_owned_capes_and_downloads_previews_without_credentials() {
    let server = tiny_http::Server::http("127.0.0.1:0").unwrap();
    let mut client = SkinClient::new().unwrap();
    client.base = format!("http://{}", server.server_addr());
    let profile = cape_profile(&client.base, Some("first"));
    let worker = std::thread::spawn(move || {
        for path in ["/minecraft/profile", "/cape.png"] {
            let request = server
                .recv_timeout(Duration::from_secs(5))
                .unwrap()
                .unwrap();
            assert_eq!(request.url(), path);
            let auth = request
                .headers()
                .iter()
                .find(|h| h.field.equiv("Authorization"));
            if path.ends_with("png") {
                assert!(auth.is_none());
                request
                    .respond(tiny_http::Response::from_data(bytes(64, 32)))
                    .unwrap();
            } else {
                assert_eq!(auth.unwrap().value.as_str(), "Bearer private-access");
                request
                    .respond(tiny_http::Response::from_string(&profile))
                    .unwrap();
            }
        }
    });
    let capes = client.capes(&session()).unwrap();
    assert_eq!(capes.len(), 2);
    assert!(capes[0].active && !capes[1].active);
    assert_eq!(capes[1].name, "Second Cape");
    assert_eq!(
        client.cape_texture(&capes[1]).unwrap().dimensions(),
        (64, 32)
    );
    let mut untrusted = capes[0].clone();
    untrusted.url = "https://example.invalid/cape.png".into();
    assert!(
        client
            .cape_texture(&untrusted)
            .unwrap_err()
            .contains("不受信任")
    );
    worker.join().unwrap();
}

#[test]
fn selects_owned_capes_and_hides_them_only_after_server_confirmation() {
    let server = tiny_http::Server::http("127.0.0.1:0").unwrap();
    let mut client = SkinClient::new().unwrap();
    client.base = format!("http://{}", server.server_addr());
    let base = client.base.clone();
    let worker = std::thread::spawn(move || {
        use tiny_http::Method::{Delete, Get, Put};
        let calls = [
            (Get, Some("first")),
            (Put, None),
            (Get, Some("second")),
            (Get, Some("second")), // Refuse a cape not owned by this account.
            (Get, Some("second")),
            (Delete, None),
            (Get, None),
            (Get, None), // Already hidden: no duplicate DELETE.
        ];
        for (method, active) in calls {
            let mut request = server
                .recv_timeout(Duration::from_secs(5))
                .unwrap()
                .unwrap();
            assert_eq!(request.method(), &method);
            assert_eq!(
                request
                    .headers()
                    .iter()
                    .find(|h| h.field.equiv("Authorization"))
                    .unwrap()
                    .value
                    .as_str(),
                "Bearer private-access"
            );
            if method == Get {
                assert_eq!(request.url(), "/minecraft/profile");
                request
                    .respond(tiny_http::Response::from_string(cape_profile(
                        &base, active,
                    )))
                    .unwrap();
            } else {
                assert_eq!(request.url(), "/minecraft/profile/capes/active");
                if method == Put {
                    let body: serde_json::Value =
                        serde_json::from_reader(request.as_reader()).unwrap();
                    assert_eq!(body, serde_json::json!({"capeId":"second"}));
                }
                request.respond(tiny_http::Response::empty(204)).unwrap();
            }
        }
    });
    let capes = client.select_cape(&session(), Some("second")).unwrap();
    assert!(!capes[0].active && capes[1].active);
    assert!(
        client
            .select_cape(&session(), Some("not-owned"))
            .unwrap_err()
            .contains("不拥有")
    );
    assert!(
        client
            .select_cape(&session(), None)
            .unwrap()
            .iter()
            .all(|c| !c.active)
    );
    assert!(
        client
            .select_cape(&session(), None)
            .unwrap()
            .iter()
            .all(|c| !c.active)
    );
    worker.join().unwrap();
}

#[test]
fn cape_failures_hide_credentials_and_reject_unconfirmed_changes() {
    let server = tiny_http::Server::http("127.0.0.1:0").unwrap();
    let mut client = SkinClient::new().unwrap();
    client.base = format!("http://{}", server.server_addr());
    let profile = cape_profile(&client.base, Some("first"));
    let worker = std::thread::spawn(move || {
        for code in [200, 429, 200, 204, 200, 200] {
            let request = server
                .recv_timeout(Duration::from_secs(5))
                .unwrap()
                .unwrap();
            let body = if request.url() == "/minecraft/profile" {
                profile.as_str()
            } else {
                "private-access private-refresh"
            };
            request
                .respond(tiny_http::Response::from_string(body).with_status_code(code))
                .unwrap();
        }
    });
    let error = client.select_cape(&session(), Some("second")).unwrap_err();
    assert!(error.contains("频繁") && !error.contains("private"));
    assert!(
        client
            .select_cape(&session(), Some("second"))
            .unwrap_err()
            .contains("尚未更新")
    );
    let mut wrong = session();
    wrong.account.id = "wrong".into();
    assert!(
        client
            .select_cape(&wrong, Some("second"))
            .unwrap_err()
            .contains("不一致")
    );
    worker.join().unwrap();
}

#[test]
fn cape_png_and_profile_state_validation_reject_invalid_previews_and_selection() {
    assert!(cape_png(&bytes(128, 64)).is_ok());
    assert!(cape_png(&bytes(64, 64)).is_err());
    assert!(cape_png(&bytes(32, 16)).is_err());
    assert!(cape_png(&bytes(2048, 1024)).is_err());
    assert!(cape_png(b"not png").is_err());
    assert!(cape_png(&vec![0; MAX_BYTES as usize + 1]).is_err());
    let mut profile: Profile = serde_json::from_str(&cape_profile(
        "https://textures.minecraft.net",
        Some("first"),
    ))
    .unwrap();
    profile.capes[1].state = "ACTIVE".into();
    assert!(profile.capes().is_err());
    let mut profile: Profile =
        serde_json::from_str(&cape_profile("https://textures.minecraft.net", None)).unwrap();
    profile.capes[1].id = "first".into();
    assert!(profile.capes().is_err());
}

fn littleskin_payload(base: &str, texture: &str, model: &str) -> (String, String) {
    use base64::Engine;
    let id = "0123456789abcdef0123456789abcdef";
    let payload = serde_json::json!({
        "textures": { "SKIN": { "url": format!("{base}{texture}"), "metadata": { "model": model } } }
    });
    let value = base64::engine::general_purpose::STANDARD.encode(payload.to_string());
    (
        format!(r#"[{{"id":"{id}","name":"Notch"}}]"#),
        serde_json::json!({
            "id": id,
            "name": "Notch",
            "properties": [{ "name": "textures", "value": value }]
        })
        .to_string(),
    )
}

#[test]
fn littleskin_lookup_downloads_skin_and_applies_slim_model() {
    let server = tiny_http::Server::http("127.0.0.1:0").unwrap();
    let base = format!("http://{}", server.server_addr());
    let mut client = LittleskinClient::new().unwrap();
    client.base = base.clone();
    let (entries, profile) = littleskin_payload(&base, "/textures/abc", "slim");
    let texture = bytes(64, 64);
    let worker = std::thread::spawn(move || {
        for path in [
            "/api/yggdrasil/api/profiles/minecraft".to_string(),
            "/api/yggdrasil/sessionserver/session/minecraft/profile/0123456789abcdef0123456789abcdef"
                .to_string(),
            "/textures/abc".to_string(),
        ] {
            let request = server
                .recv_timeout(Duration::from_secs(5))
                .unwrap()
                .unwrap();
            assert_eq!(request.url(), path);
            let response = if path == "/textures/abc" {
                tiny_http::Response::from_data(texture.clone())
            } else if path.ends_with("/minecraft") {
                tiny_http::Response::from_string(entries.clone())
            } else {
                tiny_http::Response::from_string(profile.clone())
            };
            request.respond(response).unwrap();
        }
    });
    let skin = client.fetch("Notch").unwrap();
    assert_eq!(skin.model, Model::Slim);
    assert_eq!(skin.pixels.get_pixel(8, 8).0, [20, 60, 100, 255]);
    worker.join().unwrap();
}

#[test]
fn littleskin_reports_missing_players_and_rejects_untrusted_texture_hosts() {
    let server = tiny_http::Server::http("127.0.0.1:0").unwrap();
    let mut client = LittleskinClient::new().unwrap();
    client.base = format!("http://{}", server.server_addr());
    let worker = std::thread::spawn(move || {
        let request = server
            .recv_timeout(Duration::from_secs(5))
            .unwrap()
            .unwrap();
        request
            .respond(tiny_http::Response::from_string("[]"))
            .unwrap();
    });
    assert!(client.fetch("Nobody").unwrap_err().contains("未找到"));
    worker.join().unwrap();

    let server = tiny_http::Server::http("127.0.0.1:0").unwrap();
    let base = format!("http://{}", server.server_addr());
    let mut client = LittleskinClient::new().unwrap();
    client.base = base.clone();
    let (entries, profile) =
        littleskin_payload("https://textures.minecraft.net", "/skin.png", "classic");
    let worker = std::thread::spawn(move || {
        for body in [entries, profile] {
            let request = server
                .recv_timeout(Duration::from_secs(5))
                .unwrap()
                .unwrap();
            request
                .respond(tiny_http::Response::from_string(body))
                .unwrap();
        }
    });
    assert!(
        client
            .fetch("Notch")
            .unwrap_err()
            .contains("不在受信任域名内")
    );
    worker.join().unwrap();
}

#[test]
fn littleskin_cache_keeps_pixels_and_model_for_offline_reuse() {
    let name = format!("Ls{}", &uuid::Uuid::new_v4().simple().to_string()[..8]);
    let skin = Skin {
        pixels: RgbaImage::from_pixel(64, 64, image::Rgba([9, 8, 7, 255])),
        model: Model::Slim,
    };
    store_littleskin(&name, &skin).unwrap();
    let cached = cached_littleskin(&name).unwrap();
    assert_eq!(cached.model, Model::Slim);
    assert_eq!(cached.pixels.get_pixel(20, 20).0, [9, 8, 7, 255]);
    let path = littleskin_cache_path(&name).unwrap();
    let _ = std::fs::remove_file(&path);
    let _ = std::fs::remove_file(path.with_extension("model"));
    assert!(cached_littleskin(&name).is_none());
}

#[test]
#[ignore = "requires network access to littleskin.cn"]
fn live_littleskin_lookup_returns_a_decodeable_skin() {
    let skin = LittleskinClient::new().unwrap().fetch("Luxi").unwrap();
    assert_eq!(skin.pixels.dimensions(), (64, 64));
    assert!(matches!(skin.model, Model::Classic | Model::Slim));
}

fn littleskin_cape_profile(base: &str, texture: Option<&str>) -> (String, String) {
    use base64::Engine;
    let id = "0123456789abcdef0123456789abcdef";
    let textures = match texture {
        Some(texture) => serde_json::json!({ "CAPE": { "url": format!("{base}{texture}") } }),
        None => serde_json::json!({ "SKIN": { "url": format!("{base}/textures/skin") } }),
    };
    let payload = serde_json::json!({ "textures": textures }).to_string();
    let value = base64::engine::general_purpose::STANDARD.encode(payload);
    (
        format!(r#"[{{"id":"{id}","name":"Notch"}}]"#),
        serde_json::json!({
            "id": id,
            "name": "Notch",
            "properties": [{ "name": "textures", "value": value }]
        })
        .to_string(),
    )
}

#[test]
fn littleskin_cape_lookup_downloads_the_equipped_cape() {
    let server = tiny_http::Server::http("127.0.0.1:0").unwrap();
    let base = format!("http://{}", server.server_addr());
    let mut client = LittleskinClient::new().unwrap();
    client.base = base.clone();
    let (entries, profile) = littleskin_cape_profile(&base, Some("/textures/cape"));
    let texture = image::RgbaImage::from_pixel(64, 32, image::Rgba([12, 34, 56, 255]));
    let mut png = Vec::new();
    texture
        .write_to(&mut std::io::Cursor::new(&mut png), image::ImageFormat::Png)
        .unwrap();
    let worker = std::thread::spawn(move || {
        for path in [
            "/api/yggdrasil/api/profiles/minecraft".to_string(),
            "/api/yggdrasil/sessionserver/session/minecraft/profile/0123456789abcdef0123456789abcdef"
                .to_string(),
            "/textures/cape".to_string(),
        ] {
            let request = server
                .recv_timeout(Duration::from_secs(5))
                .unwrap()
                .unwrap();
            assert_eq!(request.url(), path);
            let response = if path == "/textures/cape" {
                tiny_http::Response::from_data(png.clone())
            } else if path.ends_with("/minecraft") {
                tiny_http::Response::from_string(entries.clone())
            } else {
                tiny_http::Response::from_string(profile.clone())
            };
            request.respond(response).unwrap();
        }
    });
    let cape = client.fetch_cape("Notch").unwrap();
    assert_eq!(cape.dimensions(), (64, 32));
    assert_eq!(cape.get_pixel(10, 10).0, [12, 34, 56, 255]);
    worker.join().unwrap();
}

#[test]
fn littleskin_reports_players_without_a_cape() {
    let server = tiny_http::Server::http("127.0.0.1:0").unwrap();
    let base = format!("http://{}", server.server_addr());
    let mut client = LittleskinClient::new().unwrap();
    client.base = base.clone();
    let (entries, profile) = littleskin_cape_profile(&base, None);
    let worker = std::thread::spawn(move || {
        for body in [entries, profile] {
            let request = server
                .recv_timeout(Duration::from_secs(5))
                .unwrap()
                .unwrap();
            request
                .respond(tiny_http::Response::from_string(body))
                .unwrap();
        }
    });
    assert!(client.fetch_cape("Notch").unwrap_err().contains("没有披风"));
    worker.join().unwrap();
}

#[test]
fn littleskin_cape_cache_round_trips_and_rejects_bad_sizes() {
    let name = format!("Lc{}", &uuid::Uuid::new_v4().simple().to_string()[..8]);
    let pixels = image::RgbaImage::from_pixel(64, 32, image::Rgba([1, 2, 3, 255]));
    store_littleskin_cape(&name, &pixels).unwrap();
    let cached = cached_littleskin_cape(&name).unwrap();
    assert_eq!(cached.dimensions(), (64, 32));
    assert_eq!(cached.get_pixel(5, 5).0, [1, 2, 3, 255]);
    let path = littleskin_cape_path(&name).unwrap();
    let _ = std::fs::remove_file(&path);
    assert!(cached_littleskin_cape(&name).is_none());
    // 尺寸不符合披风比例的文件不应被当作缓存
    image::RgbaImage::from_pixel(64, 64, image::Rgba([9, 9, 9, 255]))
        .save(&path)
        .unwrap();
    assert!(cached_littleskin_cape(&name).is_none());
    let _ = std::fs::remove_file(&path);
}

#[test]
#[ignore = "requires network access to littleskin.cn"]
fn live_littleskin_cape_lookup_returns_a_decodeable_cape() {
    let cape = littleskin_cape("XiaoMing").unwrap();
    assert_eq!(cape.dimensions(), (64, 32));
}
