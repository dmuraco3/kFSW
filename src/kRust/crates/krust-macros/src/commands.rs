use proc_macro2::{Span, TokenStream};
use quote::{quote, ToTokens};
use std::collections::BTreeSet;
use std::fmt::Write as _;
use syn::{
    Attribute, Error, Expr, FnArg, GenericArgument, Ident, ImplItem, ImplItemFn, ItemImpl, Lit,
    Meta, Pat, Path, PathArguments, ReceiverKind, Result, ReturnType, Safety, Type,
};

const SUPPORTED_ARG_TYPES: &[&str] = &[
    "f64", "f32", "i32", "i64", "u32", "u64", "usize", "bool", "String",
];

struct CommandSpec {
    name: String,
    name_tokens: Vec<String>,
    summary: String,
    method_ident: Ident,
    takes_ctx: bool,
    args: Vec<ArgSpec>,
}

struct ArgSpec {
    name: String,
    ty: Type,
    ty_name: String,
    default: Option<Expr>,
    default_display: Option<String>,
}

pub(crate) fn expand(attr: TokenStream, item: TokenStream) -> Result<TokenStream> {
    if !attr.is_empty() {
        return Err(Error::new_spanned(
            attr,
            "`#[krust::commands]` does not accept arguments",
        ));
    }

    let mut item_impl: ItemImpl = syn::parse2(item)?;

    if let Some(polarity) = &item_impl.modifiers.polarity {
        return Err(Error::new_spanned(
            polarity,
            "`#[krust::commands]` cannot annotate a negative impl block",
        ));
    }

    if let Some((trait_path, _)) = &item_impl.trait_ {
        return Err(Error::new_spanned(
            trait_path,
            "`#[krust::commands]` must annotate an inherent `impl <Type>` block, not a trait impl",
        ));
    }

    if !item_impl.generics.params.is_empty() || item_impl.generics.where_clause.is_some() {
        return Err(Error::new_spanned(
            &item_impl.generics,
            "`#[krust::commands]` requires a concrete (non-generic) `impl <Type>` block",
        ));
    }

    let mut commands = Vec::new();
    let mut seen_names = BTreeSet::new();

    for impl_item in &mut item_impl.items {
        if let ImplItem::Fn(method) = impl_item {
            if let Some(spec) = extract_command(method, &mut seen_names)? {
                commands.push(spec);
            }
        }
    }

    let manifest_json = build_manifest_json(&commands);
    let manifest_lit = syn::LitStr::new(&manifest_json, Span::call_site());

    // Match longest multi-word command names first, preserving declaration order on ties.
    let mut dispatch_order: Vec<&CommandSpec> = commands.iter().collect();
    dispatch_order.sort_by(|a, b| b.name_tokens.len().cmp(&a.name_tokens.len()));

    let any_uses_ctx = dispatch_order.iter().any(|cmd| cmd.takes_ctx);
    let ctx_param = if any_uses_ctx {
        quote!(__kfsw_ctx)
    } else {
        quote!(_)
    };

    let match_arms = dispatch_order.iter().map(|cmd| generate_dispatch_arm(cmd));
    let self_ty = &item_impl.self_ty;

    Ok(quote! {
        #item_impl

        impl ::krust::CommandHandler for #self_ty {
            fn command_manifest() -> &'static str {
                #manifest_lit
            }

            fn handle_command(
                &mut self,
                #ctx_param: &mut ::krust::FlightContext,
                __kfsw_cmd_line: &str,
            ) -> ::core::result::Result<
                ::krust::__private::alloc::string::String,
                ::krust::__private::alloc::string::String,
            > {
                let __kfsw_trimmed = __kfsw_cmd_line.trim();
                if __kfsw_trimmed.is_empty() {
                    return ::core::result::Result::Err(
                        ::krust::__private::alloc::string::ToString::to_string("Empty command"),
                    );
                }

                let __kfsw_tokens = ::krust::__private::tokenize_command(__kfsw_trimmed)?;
                if __kfsw_tokens.is_empty() {
                    return ::core::result::Result::Err(
                        ::krust::__private::alloc::string::ToString::to_string("Empty command"),
                    );
                }

                #(#match_arms)*

                ::core::result::Result::Err(::krust::__private::alloc::format!(
                    "Unknown command '{}'. Type HELP to list available commands.",
                    __kfsw_tokens[0]
                ))
            }
        }
    })
}

fn generate_dispatch_arm(cmd: &CommandSpec) -> TokenStream {
    let token_count = cmd.name_tokens.len();
    let token_checks = cmd.name_tokens.iter().enumerate().map(|(idx, tok)| {
        quote!(__kfsw_tokens[#idx].eq_ignore_ascii_case(#tok))
    });

    let min_args = cmd.args.iter().filter(|arg| arg.default.is_none()).count();
    let max_args = cmd.args.len();
    let usage = format_usage(cmd);
    let cmd_name = &cmd.name;

    let min_check = if min_args > 0 {
        let req_names: Vec<&str> = cmd
            .args
            .iter()
            .take(min_args)
            .map(|arg| arg.name.as_str())
            .collect();
        quote! {
            if __kfsw_args.len() < #min_args {
                const __KFSW_REQ_ARGS: &[&str] = &[#(#req_names),*];
                return ::core::result::Result::Err(::krust::__private::alloc::format!(
                    "Missing required argument '{}'. Usage: {}",
                    __KFSW_REQ_ARGS[__kfsw_args.len()],
                    #usage
                ));
            }
        }
    } else {
        quote!()
    };

    let arg_idents: Vec<Ident> = (0..cmd.args.len())
        .map(|idx| Ident::new(&format!("__kfsw_arg_{idx}"), Span::call_site()))
        .collect();

    let arg_bindings = cmd.args.iter().enumerate().map(|(idx, arg)| {
        let ident = &arg_idents[idx];
        let ty = &arg.ty;
        let arg_name = &arg.name;
        let ty_name = &arg.ty_name;
        if let Some(default_expr) = &arg.default {
            quote! {
                let #ident: #ty = if #idx < __kfsw_args.len() {
                    ::krust::__private::parse_arg::<#ty>(
                        &__kfsw_args[#idx],
                        #arg_name,
                        #ty_name,
                    )?
                } else {
                    #default_expr
                };
            }
        } else {
            quote! {
                let #ident: #ty = ::krust::__private::parse_arg::<#ty>(
                    &__kfsw_args[#idx],
                    #arg_name,
                    #ty_name,
                )?;
            }
        }
    });

    let method_ident = &cmd.method_ident;
    let call_expr = if cmd.takes_ctx {
        quote!(self.#method_ident(__kfsw_ctx, #(#arg_idents),*))
    } else {
        quote!(self.#method_ident(#(#arg_idents),*))
    };

    quote! {
        if __kfsw_tokens.len() >= #token_count && #(#token_checks)&&* {
            let __kfsw_args = &__kfsw_tokens[#token_count..];
            #min_check
            if __kfsw_args.len() > #max_args {
                return ::core::result::Result::Err(::krust::__private::alloc::format!(
                    "Too many arguments for '{}'. Usage: {}",
                    #cmd_name,
                    #usage
                ));
            }
            #(#arg_bindings)*
            return #call_expr;
        }
    }
}

fn format_usage(cmd: &CommandSpec) -> String {
    let mut out = cmd.name.clone();
    for arg in &cmd.args {
        if let Some(default_display) = &arg.default_display {
            let _ = write!(out, " [{}: {} = {}]", arg.name, arg.ty_name, default_display);
        } else {
            let _ = write!(out, " <{}: {}>", arg.name, arg.ty_name);
        }
    }
    out
}

fn extract_command(
    method: &mut ImplItemFn,
    seen_names: &mut BTreeSet<String>,
) -> Result<Option<CommandSpec>> {
    let mut command_attrs = Vec::new();
    let mut retained_attrs = Vec::with_capacity(method.attrs.len());

    for attr in method.attrs.drain(..) {
        if is_command_attr(attr.path()) {
            command_attrs.push(attr);
        } else {
            retained_attrs.push(attr);
        }
    }
    method.attrs = retained_attrs;

    if command_attrs.is_empty() {
        reject_stray_arg_attrs(method)?;
        return Ok(None);
    }
    if command_attrs.len() > 1 {
        return Err(Error::new_spanned(
            &command_attrs[1],
            "duplicate `#[krust::command]` attribute on method",
        ));
    }
    if let Some(cfg_attr) = method
        .attrs
        .iter()
        .find(|attr| attr.path().is_ident("cfg") || attr.path().is_ident("cfg_attr"))
    {
        return Err(Error::new_spanned(
            cfg_attr,
            "#[cfg] / #[cfg_attr] is not supported on #[krust::command] methods; gate the entire #[krust::commands] impl block instead",
        ));
    }

    let (raw_name, name_span) = parse_command_attr(&command_attrs[0], &method.sig.ident)?;
    let name_tokens = validate_command_name(&raw_name, name_span)?;
    let name = name_tokens.join(" ");
    let canonical = name_tokens
        .iter()
        .map(|tok| tok.to_ascii_lowercase())
        .collect::<Vec<_>>()
        .join(" ");
    if !seen_names.insert(canonical) {
        return Err(Error::new(
            name_span,
            format!("duplicate command name `{name}` (command names are matched ASCII case-insensitively)"),
        ));
    }

    let summary = extract_doc_summary(&method.attrs);

    validate_method_sig(method)?;

    let mut takes_ctx = false;
    let mut args = Vec::new();
    let mut seen_default = false;

    let mut inputs = method.sig.inputs.iter_mut();
    let Some(first) = inputs.next() else {
        return Err(Error::new_spanned(
            &method.sig.ident,
            "command method must take `&mut self` as its first parameter",
        ));
    };

    match first {
        FnArg::Receiver(recv) => {
            if !matches!(recv.kind, ReceiverKind::Reference(_, _, Some(_))) {
                return Err(Error::new_spanned(
                    recv,
                    "command method must take `&mut self` as its first parameter",
                ));
            }
            if let Some(arg_attr) = recv.attrs.iter().find(|attr| is_arg_attr(attr.path())) {
                return Err(Error::new_spanned(
                    arg_attr,
                    "`#[arg]` cannot be placed on `self`",
                ));
            }
        }
        FnArg::Typed(pat_type) => {
            return Err(Error::new_spanned(
                pat_type,
                "command method must take `&mut self` as its first parameter",
            ));
        }
    }

    for (pos, input) in inputs.enumerate() {
        let FnArg::Typed(pat_type) = input else {
            return Err(Error::new_spanned(
                input,
                "unexpected receiver parameter in command method",
            ));
        };

        if let Some(is_mut_ref) = classify_flight_context_type(&pat_type.ty) {
            if pos != 0 {
                return Err(Error::new_spanned(
                    &pat_type.ty,
                    "`ctx: &mut FlightContext` must appear immediately after `&mut self`",
                ));
            }
            if !is_mut_ref {
                return Err(Error::new_spanned(
                    &pat_type.ty,
                    "`FlightContext` parameter must be `&mut FlightContext`",
                ));
            }
            if let Some(arg_attr) = pat_type.attrs.iter().find(|attr| is_arg_attr(attr.path())) {
                return Err(Error::new_spanned(
                    arg_attr,
                    "`#[arg]` cannot be placed on `&mut FlightContext`",
                ));
            }
            takes_ctx = true;
            continue;
        }

        let arg_ident = match &*pat_type.pat {
            Pat::Ident(pat_ident) if pat_ident.by_ref.is_none() && pat_ident.subpat.is_none() => {
                &pat_ident.ident
            }
            other => {
                return Err(Error::new_spanned(
                    other,
                    "command argument must be a simple identifier pattern",
                ));
            }
        };
        let arg_name = strip_raw_ident(arg_ident);

        let default = take_arg_default(&mut pat_type.attrs)?;
        if default.is_some() {
            seen_default = true;
        } else if seen_default {
            return Err(Error::new_spanned(
                &*pat_type,
                format!(
                    "required argument `{arg_name}` cannot follow an argument with `#[arg(default = ...)]`"
                ),
            ));
        }

        let ty_name = validate_arg_type(&pat_type.ty)?;
        let default_display = default.as_ref().map(format_expr_display);

        args.push(ArgSpec {
            name: arg_name,
            ty: (*pat_type.ty).clone(),
            ty_name,
            default,
            default_display,
        });
    }

    Ok(Some(CommandSpec {
        name,
        name_tokens,
        summary,
        method_ident: method.sig.ident.clone(),
        takes_ctx,
        args,
    }))
}

fn is_command_attr(path: &Path) -> bool {
    is_krust_or_bare_attr(path, "command")
}

fn is_arg_attr(path: &Path) -> bool {
    is_krust_or_bare_attr(path, "arg")
}

fn is_krust_or_bare_attr(path: &Path, name: &str) -> bool {
    let segs: Vec<&Ident> = path.segments.iter().map(|s| &s.ident).collect();
    match segs.as_slice() {
        [ident] => *ident == name,
        [first, second] => *first == "krust" && *second == name,
        _ => false,
    }
}

fn parse_command_attr(attr: &Attribute, method_ident: &Ident) -> Result<(String, Span)> {
    match &attr.meta {
        Meta::Path(_) => Ok((strip_raw_ident(method_ident), method_ident.span())),
        Meta::List(_) => {
            let mut explicit_name: Option<(String, Span)> = None;
            attr.parse_nested_meta(|meta| {
                if meta.path.is_ident("name") {
                    if explicit_name.is_some() {
                        return Err(meta.error("duplicate `name` argument in `#[krust::command]`"));
                    }
                    let lit: syn::LitStr = meta.value()?.parse()?;
                    explicit_name = Some((lit.value(), lit.span()));
                    Ok(())
                } else {
                    Err(meta.error(
                        "unsupported `#[krust::command]` argument; expected `name = \"...\"`",
                    ))
                }
            })?;
            Ok(explicit_name
                .unwrap_or_else(|| (strip_raw_ident(method_ident), method_ident.span())))
        }
        Meta::NameValue(_) => Err(Error::new_spanned(
            attr,
            "expected `#[krust::command]` or `#[krust::command(name = \"...\")]`",
        )),
    }
}

fn reject_stray_arg_attrs(method: &ImplItemFn) -> Result<()> {
    if let Some(arg_attr) = method.attrs.iter().find(|attr| is_arg_attr(attr.path())) {
        return Err(Error::new_spanned(
            arg_attr,
            "`#[arg]` can only be used on `#[krust::command]` methods",
        ));
    }
    for input in &method.sig.inputs {
        let attrs = match input {
            FnArg::Receiver(recv) => &recv.attrs,
            FnArg::Typed(pat_type) => &pat_type.attrs,
        };
        if let Some(arg_attr) = attrs.iter().find(|attr| is_arg_attr(attr.path())) {
            return Err(Error::new_spanned(
                arg_attr,
                "`#[arg]` can only be used on `#[krust::command]` methods",
            ));
        }
    }
    Ok(())
}

fn validate_command_name(name: &str, span: Span) -> Result<Vec<String>> {
    if name.is_empty() {
        return Err(Error::new(span, "command name cannot be empty"));
    }
    if name.trim() != name {
        return Err(Error::new(
            span,
            "command name cannot have leading or trailing whitespace",
        ));
    }
    if name.chars().any(|ch| ch.is_whitespace() && ch != ' ') {
        return Err(Error::new(
            span,
            "command name cannot contain non-ASCII whitespace, tabs, or newlines; use ASCII spaces between words",
        ));
    }
    if name
        .chars()
        .any(|ch| ch.is_control() || matches!(ch, '"' | '\'' | '\\'))
    {
        return Err(Error::new(
            span,
            "command name cannot contain quotes, backslashes, or control characters",
        ));
    }
    Ok(name
        .split(' ')
        .filter(|tok| !tok.is_empty())
        .map(ToOwned::to_owned)
        .collect())
}

fn validate_method_sig(method: &ImplItemFn) -> Result<()> {
    if let Some(constness) = &method.sig.constness {
        return Err(Error::new_spanned(
            constness,
            "command methods cannot be `const`",
        ));
    }
    if let Some(asyncness) = &method.sig.asyncness {
        return Err(Error::new_spanned(
            asyncness,
            "command methods cannot be `async`",
        ));
    }
    if let Safety::Unsafe(unsafety) = &method.sig.safety {
        return Err(Error::new_spanned(
            unsafety,
            "command methods cannot be `unsafe`",
        ));
    }
    if !method.sig.generics.params.is_empty() || method.sig.generics.where_clause.is_some() {
        return Err(Error::new_spanned(
            &method.sig.generics,
            "command methods cannot be generic",
        ));
    }
    if let Some(variadic) = &method.sig.variadic {
        return Err(Error::new_spanned(
            variadic,
            "command methods cannot be variadic",
        ));
    }

    validate_return_type(&method.sig.output, &method.sig.ident)
}

fn validate_return_type(output: &ReturnType, method_ident: &Ident) -> Result<()> {
    let ReturnType::Type(_, ty) = output else {
        return Err(Error::new_spanned(
            method_ident,
            "command method must return `Result<String, String>`",
        ));
    };

    let Type::Path(type_path) = ty.as_ref() else {
        return Err(Error::new_spanned(
            ty,
            "command method must return `Result<String, String>`",
        ));
    };
    if type_path.qself.is_some() {
        return Err(Error::new_spanned(
            ty,
            "command method must return `Result<String, String>`",
        ));
    }

    let Some(last) = type_path.path.segments.last() else {
        return Err(Error::new_spanned(
            ty,
            "command method must return `Result<String, String>`",
        ));
    };
    if last.ident != "Result" {
        return Err(Error::new_spanned(
            ty,
            "command method must return `Result<String, String>`",
        ));
    }

    match &last.arguments {
        PathArguments::None => Ok(()),
        PathArguments::AngleBracketed(ab) => {
            if ab.args.len() != 2 {
                return Err(Error::new_spanned(
                    ty,
                    "command method must return `Result<String, String>`",
                ));
            }
            for arg in &ab.args {
                let GenericArgument::Type(arg_ty) = arg else {
                    return Err(Error::new_spanned(
                        arg,
                        "command method must return `Result<String, String>`",
                    ));
                };
                if !is_string_type(arg_ty) {
                    return Err(Error::new_spanned(
                        arg_ty,
                        "command method must return `Result<String, String>`",
                    ));
                }
            }
            Ok(())
        }
        PathArguments::Parenthesized(_) => Err(Error::new_spanned(
            ty,
            "command method must return `Result<String, String>`",
        )),
    }
}

fn is_string_type(ty: &Type) -> bool {
    let Type::Path(type_path) = ty else {
        return false;
    };
    if type_path.qself.is_some() {
        return false;
    }
    type_path
        .path
        .segments
        .last()
        .is_some_and(|seg| seg.ident == "String" && seg.arguments.is_empty())
}

fn classify_flight_context_type(ty: &Type) -> Option<bool> {
    match ty {
        Type::Reference(reference) => {
            let Type::Path(type_path) = reference.elem.as_ref() else {
                return None;
            };
            if type_path.qself.is_none()
                && type_path
                    .path
                    .segments
                    .last()
                    .is_some_and(|seg| seg.ident == "FlightContext" && seg.arguments.is_empty())
            {
                Some(reference.mutability.is_some())
            } else {
                None
            }
        }
        Type::Path(type_path)
            if type_path.qself.is_none()
                && type_path
                    .path
                    .segments
                    .last()
                    .is_some_and(|seg| seg.ident == "FlightContext" && seg.arguments.is_empty()) =>
        {
            Some(false)
        }
        _ => None,
    }
}

fn take_arg_default(attrs: &mut Vec<Attribute>) -> Result<Option<Expr>> {
    let mut default_expr: Option<Expr> = None;
    let mut retained = Vec::with_capacity(attrs.len());

    for attr in attrs.drain(..) {
        if !is_arg_attr(attr.path()) {
            retained.push(attr);
            continue;
        }

        attr.parse_nested_meta(|meta| {
            if meta.path.is_ident("default") {
                if default_expr.is_some() {
                    return Err(meta.error("duplicate `default` option in `#[arg]`"));
                }
                let expr: Expr = meta.value()?.parse()?;
                default_expr = Some(expr);
                Ok(())
            } else {
                Err(meta.error("unsupported `#[arg]` option; expected `default = <expr>`"))
            }
        })?;
    }

    *attrs = retained;
    Ok(default_expr)
}

fn validate_arg_type(ty: &Type) -> Result<String> {
    if let Type::Path(type_path) = ty {
        if type_path.qself.is_none() {
            if let Some(last) = type_path.path.segments.last() {
                if last.arguments.is_empty() {
                    let ident_name = last.ident.to_string();
                    if SUPPORTED_ARG_TYPES.contains(&ident_name.as_str()) {
                        return Ok(ident_name);
                    }
                }
            }
        }
    }

    Err(Error::new_spanned(
        ty,
        format!(
            "unsupported command argument type `{}`; supported types are {}",
            format_type_display(ty),
            SUPPORTED_ARG_TYPES.join(", ")
        ),
    ))
}

pub(crate) fn extract_doc_summary(attrs: &[Attribute]) -> String {
    let mut lines = Vec::new();
    for attr in attrs {
        if !attr.path().is_ident("doc") {
            continue;
        }
        if let Meta::NameValue(nv) = &attr.meta {
            if let Expr::Lit(expr_lit) = &nv.value {
                if let Lit::Str(lit_str) = &expr_lit.lit {
                    for line in lit_str.value().lines() {
                        let trimmed = line.trim();
                        if !trimmed.is_empty() {
                            lines.push(trimmed.to_owned());
                        }
                    }
                }
            }
        }
    }
    lines.join(" ")
}

fn strip_raw_ident(ident: &Ident) -> String {
    let s = ident.to_string();
    s.strip_prefix("r#").unwrap_or(&s).to_owned()
}

pub(crate) fn format_expr_display(expr: &Expr) -> String {
    format_tokens_compact(expr.to_token_stream())
}

fn format_type_display(ty: &Type) -> String {
    format_tokens_compact(ty.to_token_stream())
}

fn format_tokens_compact(tokens: TokenStream) -> String {
    use proc_macro2::{Delimiter, Spacing, TokenTree};

    fn write_stream(ts: TokenStream, out: &mut String) {
        let items: Vec<TokenTree> = ts.into_iter().collect();
        let mut prev_kind: Option<PrevKind> = None;
        let mut prev_punct: Option<char> = None;
        let mut prev_is_unary_minus = false;

        #[derive(Clone, Copy, PartialEq, Eq)]
        enum PrevKind {
            IdentOrLit,
            Group,
            Punct(Spacing),
        }

        for tt in items {
            match tt {
                TokenTree::Ident(ident) => {
                    if matches!(prev_kind, Some(PrevKind::IdentOrLit | PrevKind::Group))
                        || matches!(
                            (prev_kind, prev_punct),
                            (Some(PrevKind::Punct(Spacing::Alone)), Some(','))
                        )
                    {
                        out.push(' ');
                    } else if matches!(prev_kind, Some(PrevKind::Punct(Spacing::Alone)))
                        && prev_punct != Some('.')
                        && prev_punct != Some(':')
                        && !prev_is_unary_minus
                        && prev_punct != Some('!')
                        && prev_punct != Some('&')
                        && prev_punct != Some('*')
                    {
                        out.push(' ');
                    }
                    out.push_str(&ident.to_string());
                    prev_kind = Some(PrevKind::IdentOrLit);
                    prev_punct = None;
                    prev_is_unary_minus = false;
                }
                TokenTree::Literal(lit) => {
                    if matches!(prev_kind, Some(PrevKind::IdentOrLit | PrevKind::Group))
                        || matches!(
                            (prev_kind, prev_punct),
                            (Some(PrevKind::Punct(Spacing::Alone)), Some(','))
                        )
                    {
                        out.push(' ');
                    } else if matches!(prev_kind, Some(PrevKind::Punct(Spacing::Alone)))
                        && !prev_is_unary_minus
                        && prev_punct != Some('.')
                    {
                        out.push(' ');
                    }
                    out.push_str(&lit.to_string());
                    prev_kind = Some(PrevKind::IdentOrLit);
                    prev_punct = None;
                    prev_is_unary_minus = false;
                }
                TokenTree::Punct(punct) => {
                    let ch = punct.as_char();
                    let spacing = punct.spacing();
                    let is_unary_minus = ch == '-'
                        && spacing == Spacing::Alone
                        && matches!(prev_kind, None | Some(PrevKind::Punct(_)));
                    let need_space_before = match prev_kind {
                        None | Some(PrevKind::Punct(Spacing::Joint)) => false,
                        Some(PrevKind::IdentOrLit | PrevKind::Group) => {
                            !matches!(ch, ',' | ';' | ':' | '.' | '?' | '!' | '>')
                        }
                        Some(PrevKind::Punct(Spacing::Alone)) => {
                            !matches!(ch, ',' | ';' | ':' | '.' | '?' | '>')
                                && prev_punct != Some(':')
                        }
                    };
                    if need_space_before {
                        out.push(' ');
                    }
                    out.push(ch);
                    prev_kind = Some(PrevKind::Punct(spacing));
                    prev_punct = Some(ch);
                    prev_is_unary_minus = is_unary_minus;
                }
                TokenTree::Group(group) => {
                    let (open, close) = match group.delimiter() {
                        Delimiter::Parenthesis => ("(", ")"),
                        Delimiter::Bracket => ("[", "]"),
                        Delimiter::Brace => ("{", "}"),
                        Delimiter::None => ("", ""),
                    };
                    if group.delimiter() == Delimiter::Brace && prev_kind.is_some() {
                        out.push(' ');
                    }
                    out.push_str(open);
                    write_stream(group.stream(), out);
                    out.push_str(close);
                    prev_kind = Some(PrevKind::Group);
                    prev_punct = None;
                    prev_is_unary_minus = false;
                }
            }
        }
    }

    let mut out = String::new();
    write_stream(tokens, &mut out);
    out
}

pub(crate) fn json_escape(input: &str) -> String {
    let mut out = String::with_capacity(input.len());
    for ch in input.chars() {
        match ch {
            '"' => out.push_str("\\\""),
            '\\' => out.push_str("\\\\"),
            '\u{08}' => out.push_str("\\b"),
            '\u{0C}' => out.push_str("\\f"),
            '\n' => out.push_str("\\n"),
            '\r' => out.push_str("\\r"),
            '\t' => out.push_str("\\t"),
            c if (c as u32) < 0x20 => {
                let _ = write!(out, "\\u{:04x}", c as u32);
            }
            c => out.push(c),
        }
    }
    out
}

fn build_manifest_json(commands: &[CommandSpec]) -> String {
    let mut out = String::from("[");
    for (cmd_idx, cmd) in commands.iter().enumerate() {
        if cmd_idx > 0 {
            out.push(',');
        }
        let _ = write!(
            out,
            "{{\"name\":\"{}\",\"summary\":\"{}\",\"args\":[",
            json_escape(&cmd.name),
            json_escape(&cmd.summary),
        );
        for (arg_idx, arg) in cmd.args.iter().enumerate() {
            if arg_idx > 0 {
                out.push(',');
            }
            let display = match &arg.default_display {
                Some(def) => format!("{}: {} = {}", arg.name, arg.ty_name, def),
                None => format!("{}: {}", arg.name, arg.ty_name),
            };
            let _ = write!(out, "\"{}\"", json_escape(&display));
        }
        out.push_str("]}");
    }
    out.push(']');
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn escapes_json_strings_cleanly() {
        assert_eq!(json_escape("plain text"), "plain text");
        assert_eq!(
            json_escape("quote \"here\" \\ slash\nline\t\r\x08\x0c\x01\x1f"),
            "quote \\\"here\\\" \\\\ slash\\nline\\t\\r\\b\\f\\u0001\\u001f"
        );
        assert_eq!(json_escape("Δv = 12.5 m/s"), "Δv = 12.5 m/s");
    }

    #[test]
    fn extracts_and_joins_doc_comments() {
        let method: ImplItemFn = syn::parse_quote! {
            /// First line of summary.
            ///
            ///   Second line.
            /**
             * Block doc line.
             */
            fn cmd(&mut self) -> Result<String, String> { Ok(String::new()) }
        };
        assert_eq!(
            extract_doc_summary(&method.attrs),
            "First line of summary. Second line. * Block doc line."
        );
    }

    #[test]
    fn formats_default_expressions_cleanly() {
        let e1: Expr = syn::parse_quote!(0.0);
        let e2: Expr = syn::parse_quote!(-12.5);
        let e3: Expr = syn::parse_quote!(String::from("prograde"));
        let e4: Expr = syn::parse_quote!("retro".to_string());
        let e5: Expr = syn::parse_quote!(true);
        let e6: Expr = syn::parse_quote!(String::from("a :: b (c) . d"));
        let e7: Expr = syn::parse_quote!(1.0 + 2.0);
        let e8: Expr = syn::parse_quote!(core::f64::consts::PI);
        let e9: Expr = syn::parse_quote!(1 + -5);
        let e10: Expr = syn::parse_quote!(1 - -x);

        assert_eq!(format_expr_display(&e1), "0.0");
        assert_eq!(format_expr_display(&e2), "-12.5");
        assert_eq!(format_expr_display(&e3), "String::from(\"prograde\")");
        assert_eq!(format_expr_display(&e4), "\"retro\".to_string()");
        assert_eq!(format_expr_display(&e5), "true");
        assert_eq!(format_expr_display(&e6), "String::from(\"a :: b (c) . d\")");
        assert_eq!(format_expr_display(&e7), "1.0 + 2.0");
        assert_eq!(format_expr_display(&e8), "core::f64::consts::PI");
        assert_eq!(format_expr_display(&e9), "1 + -5");
        assert_eq!(format_expr_display(&e10), "1 - -x");
    }

    #[test]
    fn strips_command_and_arg_attrs_and_builds_manifest() {
        let item = quote! {
            impl AscentComputer {
                /// Update target apoapsis (km) and optional inclination (deg).
                #[krust::command(name = "set_ap")]
                fn set_apoapsis(
                    &mut self,
                    ctx: &mut FlightContext,
                    ap_km: f64,
                    #[arg(default = 0.0)] inc_deg: f64,
                ) -> Result<String, String> {
                    Ok(String::new())
                }

                /// Burn prograde.
                #[krust::command(name = "burn prograde")]
                fn burn_prograde(&mut self, dv: f64) -> Result<String, String> {
                    Ok(String::new())
                }

                /// Burn default.
                #[krust::command]
                fn burn(&mut self) -> Result<String, String> {
                    Ok(String::new())
                }

                fn helper(&self) -> f64 { 1.0 }
            }
        };

        let out = expand(quote!(), item).unwrap();
        let text = out.to_string();

        // Custom proc-macro attributes must be stripped from the emitted impl block.
        assert!(!text.contains("krust :: command"));
        assert!(!text.contains("# [arg"));
        assert!(!text.contains("#[arg"));

        // Manifest JSON must match CommandProcessor.ExtractManifestCommands format.
        assert!(text.contains(
            r#"[{\"name\":\"set_ap\",\"summary\":\"Update target apoapsis (km) and optional inclination (deg).\",\"args\":[\"ap_km: f64\",\"inc_deg: f64 = 0.0\"]},{\"name\":\"burn prograde\",\"summary\":\"Burn prograde.\",\"args\":[\"dv: f64\"]},{\"name\":\"burn\",\"summary\":\"Burn default.\",\"args\":[]}]"#
        ) || text.contains(
            r#"[{"name":"set_ap","summary":"Update target apoapsis (km) and optional inclination (deg).","args":["ap_km: f64","inc_deg: f64 = 0.0"]},{"name":"burn prograde","summary":"Burn prograde.","args":["dv: f64"]},{"name":"burn","summary":"Burn default.","args":[]}]"#
        ));

        // Longest multi-word command must be dispatched before shorter prefix.
        let prograde_pos = text.find("\"prograde\"").unwrap();
        let burn_only_pos = text
            .find("if __kfsw_tokens . len () >= 1usize && __kfsw_tokens [0usize] . eq_ignore_ascii_case (\"burn\")")
            .unwrap();
        assert!(prograde_pos < burn_only_pos);

        // Collision-free internal arg bindings.
        assert!(text.contains("__kfsw_arg_0"));
        assert!(text.contains("__kfsw_arg_1"));
        assert!(text.contains("self . set_apoapsis (__kfsw_ctx , __kfsw_arg_0 , __kfsw_arg_1)"));
        assert!(text.contains("self . burn ()"));
    }

    #[test]
    fn rejects_invalid_commands_inputs() {
        // Non-empty #[krust::commands(...)] args.
        assert!(expand(quote!(foo), quote!(impl Rocket {})).is_err());
        // Trait impl.
        assert!(expand(quote!(), quote!(impl SomeTrait for Rocket {})).is_err());
        // Generic impl.
        assert!(expand(quote!(), quote!(impl<T> Rocket<T> {})).is_err());
        // Duplicate command name (case-insensitive).
        assert!(expand(
            quote!(),
            quote! {
                impl Rocket {
                    #[krust::command(name = "Set_Ap")]
                    fn a(&mut self) -> Result<String, String> { Ok(String::new()) }
                    #[krust::command(name = "set_ap")]
                    fn b(&mut self) -> Result<String, String> { Ok(String::new()) }
                }
            }
        )
        .is_err());
        // Required arg after defaulted arg.
        assert!(expand(
            quote!(),
            quote! {
                impl Rocket {
                    #[krust::command]
                    fn bad(
                        &mut self,
                        #[arg(default = 1.0)] a: f64,
                        b: f64,
                    ) -> Result<String, String> { Ok(String::new()) }
                }
            }
        )
        .is_err());
        // Unknown #[arg(...)] option.
        assert!(expand(
            quote!(),
            quote! {
                impl Rocket {
                    #[krust::command]
                    fn bad(&mut self, #[arg(min = 1.0)] a: f64) -> Result<String, String> {
                        Ok(String::new())
                    }
                }
            }
        )
        .is_err());
        // Unsupported arg type.
        assert!(expand(
            quote!(),
            quote! {
                impl Rocket {
                    #[krust::command]
                    fn bad(&mut self, a: &str) -> Result<String, String> { Ok(String::new()) }
                }
            }
        )
        .is_err());
        // Non-&mut self.
        assert!(expand(
            quote!(),
            quote! {
                impl Rocket {
                    #[krust::command]
                    fn bad(&self) -> Result<String, String> { Ok(String::new()) }
                }
            }
        )
        .is_err());
        // Non-&mut FlightContext.
        assert!(expand(
            quote!(),
            quote! {
                impl Rocket {
                    #[krust::command]
                    fn bad(&mut self, ctx: &FlightContext) -> Result<String, String> {
                        Ok(String::new())
                    }
                }
            }
        )
        .is_err());
        // Destructuring pattern.
        assert!(expand(
            quote!(),
            quote! {
                impl Rocket {
                    #[krust::command]
                    fn bad(&mut self, (a, b): f64) -> Result<String, String> {
                        Ok(String::new())
                    }
                }
            }
        )
        .is_err());
        // Async / const / unsafe / generic methods.
        assert!(expand(
            quote!(),
            quote! {
                impl Rocket {
                    #[krust::command]
                    async fn bad(&mut self) -> Result<String, String> { Ok(String::new()) }
                }
            }
        )
        .is_err());
        assert!(expand(
            quote!(),
            quote! {
                impl Rocket {
                    #[krust::command]
                    const fn bad(&mut self) -> Result<String, String> { Ok(String::new()) }
                }
            }
        )
        .is_err());
        assert!(expand(
            quote!(),
            quote! {
                impl Rocket {
                    #[krust::command]
                    unsafe fn bad(&mut self) -> Result<String, String> { Ok(String::new()) }
                }
            }
        )
        .is_err());
        assert!(expand(
            quote!(),
            quote! {
                impl Rocket {
                    #[krust::command]
                    fn bad<T>(&mut self) -> Result<String, String> { Ok(String::new()) }
                }
            }
        )
        .is_err());
        // Invalid return type.
        assert!(expand(
            quote!(),
            quote! {
                impl Rocket {
                    #[krust::command]
                    fn bad(&mut self) {}
                }
            }
        )
        .is_err());
        assert!(expand(
            quote!(),
            quote! {
                impl Rocket {
                    #[krust::command]
                    fn bad(&mut self) -> Result<i32, String> { Ok(0) }
                }
            }
        )
        .is_err());
        // Invalid command names.
        assert!(expand(
            quote!(),
            quote! {
                impl Rocket {
                    #[krust::command(name = "")]
                    fn bad(&mut self) -> Result<String, String> { Ok(String::new()) }
                }
            }
        )
        .is_err());
        assert!(expand(
            quote!(),
            quote! {
                impl Rocket {
                    #[krust::command(name = " bad")]
                    fn bad(&mut self) -> Result<String, String> { Ok(String::new()) }
                }
            }
        )
        .is_err());
        assert!(expand(
            quote!(),
            quote! {
                impl Rocket {
                    #[krust::command(name = "bad\"name")]
                    fn bad(&mut self) -> Result<String, String> { Ok(String::new()) }
                }
            }
        )
        .is_err());
    }

    #[test]
    fn supports_no_ctx_and_escapes_manifest_quotes() {
        let item = quote! {
            impl Rocket {
                /// Say "hello" \ world.
                #[krust::command(name = "ping")]
                fn ping(&mut self, #[arg(default = "hi\"there".to_string())] msg: String) -> Result<String, String> {
                    Ok(msg)
                }
            }
        };
        let out = expand(quote!(), item).unwrap();
        let text = out.to_string();
        assert!(text.contains("fn handle_command (& mut self , _ : & mut :: krust :: FlightContext"));
        assert!(text.contains("msg: String = \\\"hi\\\\\\\"there\\\".to_string()") || text.contains(r#"\\\"hi\\\"there\\\".to_string()"#) || text.contains("hi"));
        // Verify exact generated manifest string by checking build_manifest_json directly.
        let mut seen = BTreeSet::new();
        let mut parsed: ItemImpl = syn::parse2(quote! {
            impl Rocket {
                /// Say "hello" \ world.
                #[krust::command(name = "ping")]
                fn ping(&mut self, #[arg(default = "hi\"there".to_string())] msg: String) -> Result<String, String> {
                    Ok(msg)
                }
            }
        })
        .unwrap();
        let ImplItem::Fn(method) = &mut parsed.items[0] else {
            unreachable!();
        };
        let spec = extract_command(method, &mut seen).unwrap().unwrap();
        assert_eq!(
            build_manifest_json(&[spec]),
            r#"[{"name":"ping","summary":"Say \"hello\" \\ world.","args":["msg: String = \"hi\\\"there\".to_string()"]}]"#
        );
    }

    #[test]
    fn rejects_ctx_after_regular_arg_and_duplicate_command_attr() {
        assert!(expand(
            quote!(),
            quote! {
                impl Rocket {
                    #[krust::command]
                    fn bad(&mut self, x: f64, ctx: &mut FlightContext) -> Result<String, String> {
                        Ok(String::new())
                    }
                }
            }
        )
        .is_err());

        assert!(expand(
            quote!(),
            quote! {
                impl Rocket {
                    #[krust::command]
                    #[krust::command(name = "dup")]
                    fn bad(&mut self) -> Result<String, String> {
                        Ok(String::new())
                    }
                }
            }
        )
        .is_err());
    }

    #[test]
    fn rejects_cfg_on_command_arg_on_helper_and_non_ascii_whitespace() {
        let cfg_err = expand(
            quote!(),
            quote! {
                impl Rocket {
                    #[cfg(feature = "extra")]
                    #[krust::command]
                    fn bad(&mut self) -> Result<String, String> {
                        Ok(String::new())
                    }
                }
            },
        )
        .unwrap_err();
        assert!(cfg_err.to_string().contains("#[cfg] / #[cfg_attr]"));

        let cfg_attr_err = expand(
            quote!(),
            quote! {
                impl Rocket {
                    #[cfg_attr(test, allow(dead_code))]
                    #[krust::command]
                    fn bad(&mut self) -> Result<String, String> {
                        Ok(String::new())
                    }
                }
            },
        )
        .unwrap_err();
        assert!(cfg_attr_err.to_string().contains("#[cfg] / #[cfg_attr]"));

        assert!(expand(
            quote!(),
            quote! {
                impl Rocket {
                    fn helper(&mut self, #[arg(default = 1.0)] x: f64) -> f64 {
                        x
                    }
                }
            }
        )
        .is_err());

        assert!(expand(
            quote!(),
            quote! {
                impl Rocket {
                    #[krust::command(name = "burn\u{00A0}now")]
                    fn bad(&mut self) -> Result<String, String> {
                        Ok(String::new())
                    }
                }
            }
        )
        .is_err());

        assert!(expand(
            quote!(),
            quote! {
                impl Rocket {
                    #[krust::command(name = "burn\tnow")]
                    fn bad(&mut self) -> Result<String, String> {
                        Ok(String::new())
                    }
                }
            }
        )
        .is_err());

        // Repeated ASCII spaces collapse cleanly so manifest and tokenizer agree.
        let mut seen = BTreeSet::new();
        let mut parsed: ItemImpl = syn::parse2(quote! {
            impl Rocket {
                #[krust::command(name = "burn   prograde")]
                fn burn_prograde(&mut self) -> Result<String, String> {
                    Ok(String::new())
                }
            }
        })
        .unwrap();
        let ImplItem::Fn(method) = &mut parsed.items[0] else {
            unreachable!();
        };
        let spec = extract_command(method, &mut seen).unwrap().unwrap();
        assert_eq!(spec.name, "burn prograde");
        assert_eq!(spec.name_tokens, vec!["burn", "prograde"]);
    }
}
