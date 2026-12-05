fn main() {
    let config = slint_build::CompilerConfiguration::new().with_style("fluent".into());
    slint_build::compile_with_config("ui/app.slint", config).expect("界面编译失败");

    // 程序图标和版本信息，只在编译 Windows 版时写入 exe
    if std::env::var("CARGO_CFG_TARGET_OS").as_deref() == Ok("windows") && std::env::var("CARGO_CFG_TARGET_ENV").as_deref() == Ok("msvc") {
        #[cfg(windows)]
        {
            let mut res = winresource::WindowsResource::new();
            res.set_icon("assets/app.ico");
            res.set("ProductName", "BetterUnzip");
            res.set("FileDescription", "BetterUnzip");
            res.compile().expect("无法写入图标");
        }
    }
}
