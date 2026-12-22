//! Procedural macros for the `kRust` guest SDK.
//!
//! Exports:
//! - [`app`]: annotates `impl FlightSoftware for T` to emit `wasm32` ABI exports
//!   backed by a `WasmCell<T>` singleton (zero `static mut`).
//! - [`commands`]: annotates an inherent `impl T` block containing
//!   `#[krust::command]` methods to generate `impl krust::CommandHandler for T`
//!   and a JSON manifest compatible with `CommandProcessor.ExtractManifestCommands`.

mod app;
mod commands;

use proc_macro::TokenStream;

/// Generates `kFSW` WASM exports for a concrete `impl FlightSoftware for T` block.
#[proc_macro_attribute]
pub fn app(attr: TokenStream, item: TokenStream) -> TokenStream {
    match app::expand(attr.into(), item.into()) {
        Ok(tokens) => tokens.into(),
        Err(err) => err.to_compile_error().into(),
    }
}

/// Generates `impl krust::CommandHandler for T` from `#[krust::command]` methods.
#[proc_macro_attribute]
pub fn commands(attr: TokenStream, item: TokenStream) -> TokenStream {
    match commands::expand(attr.into(), item.into()) {
        Ok(tokens) => tokens.into(),
        Err(err) => err.to_compile_error().into(),
    }
}
