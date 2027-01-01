use super::*;

const PARKED: &str = ".SuMaFiLe-0123456789abcdef0123456789ABCDEF.original";

fn text(path: &Path) -> String {
    path.to_string_lossy().into_owned()
}

#[test]
fn moving_a_local_tree_into_a_zip_leaves_parked_files_and_the_zip_in_place() {
    let root = unique_temp_dir("keep-local");
    let source = root.join("folder");
    fs::create_dir_all(source.join("sub")).unwrap();
    let parked = source.join("sub").join(PARKED);
    fs::write(&parked, b"original").unwrap();
    let archive = root.join("target.zip");
    write_test_zip(&archive, &[("keep", b"existing")]);
    let before = fs::read(&archive).unwrap();

    assert!(move_entry_resolved(text(&source), text(&archive), "error".into()).is_err());
    assert!(copy_entry_resolved(text(&parked), text(&archive), "error".into()).is_err());
    assert_eq!(fs::read(parked).unwrap(), b"original");
    assert_eq!(fs::read(archive).unwrap(), before);
    fs::remove_dir_all(root).unwrap();
}

#[test]
fn a_local_replacement_cannot_retire_a_folder_with_recovery_data() {
    let root = unique_temp_dir("keep-replaced");
    let local = root.join("folder");
    fs::create_dir_all(&local).unwrap();
    fs::write(local.join(PARKED), b"original").unwrap();
    let archive = root.join("source.zip");
    write_test_zip(&archive, &[("folder", b"replacement")]);
    let source = build_virtual_archive_path(&archive, Path::new("folder"));

    assert!(copy_entry_resolved(source.clone(), text(&root), "replace".into()).is_err());
    assert_eq!(fs::read(local.join(PARKED)).unwrap(), b"original");
    let copy = copy_entry_resolved(source, text(&root), "keep-both".into()).unwrap();
    assert_eq!(fs::read(copy).unwrap(), b"replacement");
    fs::remove_dir_all(root).unwrap();
}

#[test]
fn a_selective_export_cannot_replace_a_parked_original() {
    let root = unique_temp_dir("keep-export");
    let archive = root.join("source.zip");
    write_test_zip(&archive, &[(PARKED, b"foreign")]);
    fs::write(root.join(PARKED), b"retained").unwrap();
    let source = build_virtual_archive_path(&archive, Path::new(PARKED));
    let before = fs::read(&archive).unwrap();

    assert!(move_entry_resolved(source, text(&root), "replace".into()).is_err());
    assert_eq!(fs::read(root.join(PARKED)).unwrap(), b"retained");
    assert_eq!(fs::read(archive).unwrap(), before);
    fs::remove_dir_all(root).unwrap();
}

#[test]
fn a_new_archive_refuses_recovery_data_before_creating_the_output() {
    let root = unique_temp_dir("no-pack");
    let input = root.join("input");
    fs::create_dir(&input).unwrap();
    fs::write(input.join(PARKED), b"retained").unwrap();
    let (engine, _registration) = register_json_engine("com.test.nopack", ".nopack", false);
    for format in ["zip", "tar", "nopack"] {
        let archive = root.join(format!("new.{format}"));
        assert!(create_archive(vec![text(&input)], text(&archive), format.into()).is_err());
        assert!(!archive.exists());
    }
    assert!(engine.calls().is_empty());
    fs::remove_dir_all(root).unwrap();
}

#[test]
fn full_extraction_maps_reserved_names_without_collisions_or_rewriting_the_archive() {
    let root = unique_temp_dir("safe-extract");
    let (_engine, _registration) = register_json_engine("com.test.keepname", ".keepname", false);
    let zip = root.join("source.zip");
    let plugin = root.join("source.keepname");
    let exact = format!("docs/{PARKED}");
    let alias = format!("docs/_{PARKED}");
    write_test_zip(&zip, &[(&exact, b"foreign"), (&alias, b"literal")]);
    write_json_archive(
        &plugin,
        &[(&exact, false, "foreign"), (&alias, false, "literal")],
    );

    for (archive, folder) in [(&zip, "out"), (&plugin, "via-plugin")] {
        let before = fs::read(archive).unwrap();
        let out = root.join(folder);
        extract_archive(text(archive), text(&out)).unwrap();
        assert!(!out.join(&exact).exists());
        assert_eq!(fs::read(out.join(&alias)).unwrap(), b"literal");
        let suffix = alias.replace(".original", " (1).original");
        assert_eq!(fs::read(out.join(suffix)).unwrap(), b"foreign");
        assert_eq!(fs::read(archive).unwrap(), before);
    }
    let exact_entries =
        plan_extract_paths(&[(exact.clone(), false)], "Zip", EntryNames::Exact).unwrap();
    assert_eq!(exact_entries[0], Path::new(&exact));
    fs::remove_dir_all(root).unwrap();
}
