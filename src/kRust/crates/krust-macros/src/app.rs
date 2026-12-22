use proc_macro2::TokenStream;
use quote::quote;
use syn::parse::Parser;
use syn::{Error, ItemImpl, LitStr, Result};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Codec {
    Json,
    Postcard,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct AppArgs {
    pub(crate) commands: bool,
    pub(crate) no_std: bool,
    pub(crate) codec: Codec,
}

impl Default for AppArgs {
    fn default() -> Self {
        Self {
            commands: false,
            no_std: false,
            codec: Codec::Json,
        }
    }
}

pub(crate) fn parse_app_args(attr: TokenStream) -> Result<AppArgs> {
    let mut commands = false;
    let mut no_std = false;
    let mut codec: Option<Codec> = None;

    let parser = syn::meta::parser(|meta| {
        if meta.path.is_ident("commands") {
            if commands {
                return Err(meta.error("duplicate `commands` flag in `#[krust::app]`"));
            }
            commands = true;
            Ok(())
        } else if meta.path.is_ident("no_std") {
            if no_std {
                return Err(meta.error("duplicate `no_std` flag in `#[krust::app]`"));
            }
            no_std = true;
            Ok(())
        } else if meta.path.is_ident("codec") {
            if codec.is_some() {
                return Err(meta.error("duplicate `codec` argument in `#[krust::app]`"));
            }
            let lit: LitStr = meta.value()?.parse()?;
            match lit.value().as_str() {
                "json" => codec = Some(Codec::Json),
                "postcard" => codec = Some(Codec::Postcard),
                other => {
                    return Err(Error::new_spanned(
                        &lit,
                        format!("unsupported codec `{other}`; expected \"json\" or \"postcard\""),
                    ));
                }
            }
            Ok(())
        } else {
            Err(meta.error(
                "unsupported `#[krust::app]` argument; expected `commands`, `no_std`, or `codec = \"json\" | \"postcard\"`",
            ))
        }
    });

    parser.parse2(attr)?;

    Ok(AppArgs {
        commands,
        no_std,
        codec: codec.unwrap_or(Codec::Json),
    })
}

pub(crate) fn expand(attr: TokenStream, item: TokenStream) -> Result<TokenStream> {
    let args = parse_app_args(attr)?;
    let item_impl: ItemImpl = syn::parse2(item)?;

    if let Some(polarity) = &item_impl.modifiers.polarity {
        return Err(Error::new_spanned(
            polarity,
            "`#[krust::app]` cannot annotate a negative trait implementation",
        ));
    }

    if !item_impl.generics.params.is_empty() || item_impl.generics.where_clause.is_some() {
        return Err(Error::new_spanned(
            &item_impl.generics,
            "`#[krust::app]` requires a concrete (non-generic) `impl FlightSoftware for <Type>` block",
        ));
    }

    let Some((trait_path, _)) = &item_impl.trait_ else {
        return Err(Error::new_spanned(
            &item_impl.self_ty,
            "`#[krust::app]` must annotate `impl FlightSoftware for <Type>`",
        ));
    };

    let is_flight_software = trait_path
        .segments
        .last()
        .is_some_and(|seg| seg.ident == "FlightSoftware");
    if !is_flight_software {
        return Err(Error::new_spanned(
            trait_path,
            "`#[krust::app]` must annotate `impl FlightSoftware for <Type>`",
        ));
    }

    let self_ty = &item_impl.self_ty;

    let (save_fn, load_fn) = match args.codec {
        Codec::Json => (
            quote!(dispatch_save_state_json),
            quote!(dispatch_load_state_json),
        ),
        Codec::Postcard => (
            quote!(dispatch_save_state_postcard),
            quote!(dispatch_load_state_postcard),
        ),
    };

    let command_exports = if args.commands {
        quote! {
            #[no_mangle]
            pub extern "C" fn kfsw_get_command_manifest(
                buf_ptr: ::core::primitive::u32,
                buf_cap: ::core::primitive::u32,
            ) -> ::core::primitive::i32 {
                ::krust::__private::dispatch_get_command_manifest::<#self_ty>(buf_ptr, buf_cap)
            }

            #[no_mangle]
            pub extern "C" fn kfsw_on_command(
                cmd_ptr: ::core::primitive::u32,
                cmd_len: ::core::primitive::u32,
                resp_ptr: ::core::primitive::u32,
                resp_cap: ::core::primitive::u32,
            ) -> ::core::primitive::i32 {
                ::krust::__private::dispatch_on_command::<#self_ty>(
                    &__KFSW_APP,
                    cmd_ptr,
                    cmd_len,
                    resp_ptr,
                    resp_cap,
                )
            }
        }
    } else {
        quote!()
    };

    let panic_handler = if args.no_std {
        quote! {
            #[panic_handler]
            fn __kfsw_panic_handler(info: &::core::panic::PanicInfo<'_>) -> ! {
                ::krust::__private::handle_no_std_panic(info)
            }
        }
    } else {
        quote!()
    };

    let native_bounds = if args.commands {
        quote!(::krust::FlightSoftware + ::krust::CommandHandler)
    } else {
        quote!(::krust::FlightSoftware)
    };

    Ok(quote! {
        #item_impl

        #[cfg(target_arch = "wasm32")]
        const _: () = {
            static __KFSW_APP: ::krust::__private::WasmCell<#self_ty> =
                ::krust::__private::WasmCell::new();

            #[no_mangle]
            pub extern "C" fn kfsw_abi_version() -> ::core::primitive::u32 {
                ::krust::__private::krust_sys::ABI_VERSION_CURRENT
            }

            #[no_mangle]
            pub extern "C" fn kfsw_alloc(
                size: ::core::primitive::u32,
                align: ::core::primitive::u32,
            ) -> ::core::primitive::u32 {
                ::krust::__private::alloc_bytes(size, align)
            }

            #[no_mangle]
            pub extern "C" fn kfsw_free(
                ptr: ::core::primitive::u32,
                size: ::core::primitive::u32,
                align: ::core::primitive::u32,
            ) {
                ::krust::__private::free_bytes(ptr, size, align)
            }

            #[no_mangle]
            pub extern "C" fn kfsw_init() -> ::core::primitive::i32 {
                ::krust::__private::dispatch_init::<#self_ty>(&__KFSW_APP)
            }

            #[no_mangle]
            pub extern "C" fn kfsw_tick(
                tlm_ptr: ::core::primitive::u32,
                cmd_ptr: ::core::primitive::u32,
            ) -> ::core::primitive::i32 {
                ::krust::__private::dispatch_tick::<#self_ty>(&__KFSW_APP, tlm_ptr, cmd_ptr)
            }

            #[no_mangle]
            pub extern "C" fn kfsw_on_abort(
                reason_ptr: ::core::primitive::u32,
                reason_len: ::core::primitive::u32,
            ) -> ::core::primitive::i32 {
                ::krust::__private::dispatch_on_abort::<#self_ty>(
                    &__KFSW_APP,
                    reason_ptr,
                    reason_len,
                )
            }

            #[no_mangle]
            pub extern "C" fn kfsw_save_state(
                buf_ptr: ::core::primitive::u32,
                buf_cap: ::core::primitive::u32,
                out_schema_ver_ptr: ::core::primitive::u32,
            ) -> ::core::primitive::i32 {
                ::krust::__private::#save_fn::<#self_ty>(
                    &__KFSW_APP,
                    buf_ptr,
                    buf_cap,
                    out_schema_ver_ptr,
                )
            }

            #[no_mangle]
            pub extern "C" fn kfsw_load_state(
                buf_ptr: ::core::primitive::u32,
                buf_len: ::core::primitive::u32,
                schema_ver: ::core::primitive::u32,
            ) -> ::core::primitive::i32 {
                ::krust::__private::#load_fn::<#self_ty>(
                    &__KFSW_APP,
                    buf_ptr,
                    buf_len,
                    schema_ver,
                )
            }

            #command_exports
            #panic_handler
        };

        #[cfg(not(target_arch = "wasm32"))]
        const _: () = {
            #[allow(dead_code)]
            fn __kfsw_assert_impl()
            where
                #self_ty: #native_bounds,
            {
            }
        };
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sample_impl() -> TokenStream {
        quote! {
            impl FlightSoftware for MyRocket {
                type State = MyState;
                fn init(ctx: &mut FlightContext) -> Self { Self }
                fn tick(&mut self, ctx: &mut FlightContext, tlm: &TelemetryFrame, cmd: &mut ControlCommand) {}
                fn state(&self) -> &Self::State { &self.state }
                fn restore(ctx: &mut FlightContext, state: Self::State) -> Self { Self }
            }
        }
    }

    #[test]
    fn parses_default_and_all_valid_flag_combinations() {
        assert_eq!(
            parse_app_args(quote!()).unwrap(),
            AppArgs {
                commands: false,
                no_std: false,
                codec: Codec::Json,
            }
        );
        assert_eq!(
            parse_app_args(quote!(commands)).unwrap(),
            AppArgs {
                commands: true,
                no_std: false,
                codec: Codec::Json,
            }
        );
        assert_eq!(
            parse_app_args(quote!(codec = "postcard", commands)).unwrap(),
            AppArgs {
                commands: true,
                no_std: false,
                codec: Codec::Postcard,
            }
        );
        assert_eq!(
            parse_app_args(quote!(no_std, codec = "postcard")).unwrap(),
            AppArgs {
                commands: false,
                no_std: true,
                codec: Codec::Postcard,
            }
        );
        assert_eq!(
            parse_app_args(quote!(no_std, codec = "json", commands)).unwrap(),
            AppArgs {
                commands: true,
                no_std: true,
                codec: Codec::Json,
            }
        );
    }

    #[test]
    fn rejects_invalid_app_args() {
        assert!(parse_app_args(quote!(commands, commands)).is_err());
        assert!(parse_app_args(quote!(no_std, no_std)).is_err());
        assert!(parse_app_args(quote!(codec = "json", codec = "postcard")).is_err());
        assert!(parse_app_args(quote!(codec = "cbor")).is_err());
        assert!(parse_app_args(quote!(unknown_flag)).is_err());
        assert!(parse_app_args(quote!(commands = true)).is_err());
        assert!(parse_app_args(quote!(no_std(foo))).is_err());
    }

    #[test]
    fn rejects_invalid_app_items() {
        assert!(expand(quote!(), quote!(impl MyRocket {})).is_err());
        assert!(expand(quote!(), quote!(impl OtherTrait for MyRocket {})).is_err());
        assert!(expand(quote!(), quote!(impl<T> FlightSoftware for MyRocket<T> {})).is_err());
        assert!(expand(quote!(), quote!(impl !FlightSoftware for MyRocket {})).is_err());
        assert!(expand(
            quote!(),
            quote!(impl FlightSoftware for MyRocket where u32: Copy {})
        )
        .is_err());
    }

    #[test]
    fn expands_wasm_exports_without_static_mut() {
        let out = expand(quote!(commands, no_std, codec = "postcard"), sample_impl())
            .unwrap()
            .to_string();

        assert!(!out.contains("static mut"));
        assert!(out.contains("WasmCell"));
        assert!(out.contains("kfsw_abi_version"));
        assert!(out.contains("kfsw_alloc"));
        assert!(out.contains("kfsw_free"));
        assert!(out.contains("kfsw_init"));
        assert!(out.contains("kfsw_tick"));
        assert!(out.contains("kfsw_on_abort"));
        assert!(out.contains("dispatch_save_state_postcard"));
        assert!(out.contains("dispatch_load_state_postcard"));
        assert!(out.contains("kfsw_get_command_manifest"));
        assert!(out.contains("kfsw_on_command"));
        assert!(out.contains("# [panic_handler]"));
        assert!(out.contains("handle_no_std_panic"));
        assert!(out.contains("target_arch = \"wasm32\""));
        assert!(out.contains("not (target_arch = \"wasm32\")"));
        assert!(out.contains("CommandHandler"));
    }

    #[test]
    fn omits_command_and_panic_exports_by_default() {
        let out = expand(quote!(), sample_impl()).unwrap().to_string();

        assert!(out.contains("dispatch_save_state_json"));
        assert!(out.contains("dispatch_load_state_json"));
        assert!(!out.contains("kfsw_get_command_manifest"));
        assert!(!out.contains("kfsw_on_command"));
        assert!(!out.contains("panic_handler"));
        assert!(!out.contains("CommandHandler"));
    }

    #[test]
    fn accepts_qualified_flight_software_path() {
        let item = quote! {
            impl ::krust::FlightSoftware for crate::flight::Guidance {
                type State = GuidanceState;
                fn init(ctx: &mut FlightContext) -> Self { Self }
                fn tick(&mut self, ctx: &mut FlightContext, tlm: &TelemetryFrame, cmd: &mut ControlCommand) {}
                fn state(&self) -> &Self::State { &self.state }
                fn restore(ctx: &mut FlightContext, state: Self::State) -> Self { Self }
            }
        };
        let out = expand(quote!(codec = "json"), item).unwrap().to_string();
        assert!(out.contains("dispatch_init :: < crate :: flight :: Guidance >"));
    }
}
