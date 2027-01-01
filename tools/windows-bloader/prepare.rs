//! Offline staging for BeDD's private GDK test instance only.
//! Reuse Copper's PE library unchanged. No target, module or export arguments.
#![allow(dead_code, unused_imports)]
#[cfg_attr(cgl_nested_snapshot, path = "../../../../CGL/CGL/src-tauri/src/pe/mod.rs")]
#[cfg_attr(not(cgl_nested_snapshot), path = "../../../CGL/src-tauri/src/pe/mod.rs")]
mod pe;
use std::{env, fs, io::Write, path::Path};

fn main() -> Result<(), Box<dyn std::error::Error>> {
    let root = env::current_dir()?;
    if env::args_os().count() != 1
        || !root.file_name().unwrap_or_default().to_string_lossy().starts_with("cgl-")
        || !Path::new(".bedd/clone.json").is_file()
        || !Path::new("mods/PreLoader/bloader.json").is_file()
        || !Path::new("mods/BeDD/BeDD.dll").is_file()
        || !Path::new("BLoader.dll").is_file()
        || Path::new(".copper-instance-source-id").exists()
    {
        return Err("expected a registered BeDD clone".into());
    }
    let image = pe::parse(fs::read("Minecraft.Windows.exe")?)?;
    if !image.is_x64() || image.imported_dlls()?.iter().any(|d|
        ["CopperCoreHook.dll", "LeviLauncher.dll", "PreLoader.dll", "BLoader.dll"]
            .iter().any(|s| s.eq_ignore_ascii_case(d))) {
        return Err("expected an original Windows x64 game image".into());
    }
    let prepared = image.plan_add_import("BLoader.dll", "DllMain")?.apply(&image)?;
    let mut staged = fs::OpenOptions::new().write(true).create_new(true)
        .open(".bedd/game.pending")?;
    staged.write_all(&prepared)?;
    staged.sync_all()?;
    Ok(())
}
