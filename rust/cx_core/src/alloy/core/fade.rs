//! A content stage that puts an object's fade aside (`ContentStage`). The stock opener multiplies the material's alpha, an
//! object's fade with it, into the colour (`inc_standard` 8193.37:171, `FragmentColor.a *= materialFrontDiffuse.a`), so a
//! stage that writes the alpha outright behind it drops the fade: the engine draws the part unfaded. A hair stage that
//! hands its strand mask back that way keeps a hiding character's hair solid on a see-through body. A dye stage that writes 1
//! there and hands the material's alpha back behind the light still fades with its wearer.

use super::content_stage::{
    ac_find_matching_brace, ac_is_alpha_swizzle_char, ac_is_ascii_ws, ac_is_ident_cont, ac_is_swizzle_char,
    ac_starts_with_at, parse_top_call, split_statements,
};

const OPENER: &str = "SetupStandardShaderInputs";
const LIGHTING: &str = "ApplyStandardShader";
#[cfg_attr(verus_keep_ghost, verifier::external)]
const COLOUR: &[u8] = b"FragmentColor";
#[cfg_attr(verus_keep_ghost, verifier::external)]
const MATERIAL: &[u8] = b"materialFrontDiffuse";

/// Does `main` set the colour's alpha outright between the stock opener and its lighting call, both top-level statements of
/// it, and never read the material's alpha back behind the light? A compound write (`*=`), or a `vec4` whose alpha is the
/// colour's own, carries the fade. `flat` is the stage's own text, its comments gone and CX's branch taken.
#[cfg_attr(verus_keep_ghost, verifier::external)]
pub fn ac_drops_fade(flat: &str) -> bool {
    let b = flat.as_bytes();
    let Some(open) = main_open(b) else { return false };
    let Some(close) = ac_find_matching_brace(b, open) else { return false };
    let calls = |&(s, e): &(usize, usize), name: &str| {
        flat.get(s..e).and_then(parse_top_call).is_some_and(|(called, args)| called == name && args.is_empty())
    };
    let statements = split_statements(b, open + 1, close);
    let mut rest = statements.iter().skip_while(|st| !calls(st, OPENER));
    let Some(&(_, from)) = rest.next() else { return false };
    let Some(&(to, behind)) = rest.find(|st| calls(st, LIGHTING)) else { return false };
    sets_alpha(&b[from..to]) && !reads_material_alpha(&b[behind..close])
}

/// The first place at or past `i` that is no blank.
#[cfg_attr(verus_keep_ghost, verifier::external)]
fn past_blanks(b: &[u8], mut i: usize) -> usize {
    while i < b.len() && ac_is_ascii_ws(b[i]) {
        i += 1;
    }
    i
}

/// Where the body of the first `void main()` opens.
#[cfg_attr(verus_keep_ghost, verifier::external)]
fn main_open(b: &[u8]) -> Option<usize> {
    let word = |at: usize, w: &[u8]| {
        ac_starts_with_at(b, at, w) && b.get(at + w.len()).is_none_or(|&c| !ac_is_ident_cont(c))
    };
    (0..b.len()).find_map(|i| {
        if i > 0 && ac_is_ident_cont(b[i - 1]) || !word(i, b"void") {
            return None;
        }
        let name = past_blanks(b, i + 4);
        if !word(name, b"main") {
            return None;
        }
        let mut p = past_blanks(b, name + 4);
        if b.get(p) != Some(&b'(') {
            return None;
        }
        p = past_blanks(b, p + 1);
        if word(p, b"void") {
            p = past_blanks(b, p + 4);
        }
        if b.get(p) != Some(&b')') {
            return None;
        }
        b[p..].iter().position(|&c| c == b'{').map(|k| p + k)
    })
}

/// Is there a plain write to the colour's alpha in `b`: `FragmentColor.a = x`, or `FragmentColor = vec4(rgb, x)` where `x`
/// is not the colour's own alpha?
#[cfg_attr(verus_keep_ghost, verifier::external)]
fn sets_alpha(b: &[u8]) -> bool {
    let mut i = 0;
    while i < b.len() {
        if i > 0 && ac_is_ident_cont(b[i - 1]) || !ac_starts_with_at(b, i, COLOUR) {
            i += 1;
            continue;
        }
        i += COLOUR.len();
        let mut p = past_blanks(b, i);
        let swizzle = b.get(p) == Some(&b'.');
        let mut alpha = false;
        if swizzle {
            p = past_blanks(b, p + 1);
            let letters = b[p..].iter().take(4).take_while(|&&c| ac_is_swizzle_char(c)).count();
            alpha = b[p..p + letters].iter().any(|&c| ac_is_alpha_swizzle_char(c));
            p = past_blanks(b, p + letters);
        }
        if b.get(p) != Some(&b'=') || b.get(p + 1) == Some(&b'=') {
            continue;
        }
        if swizzle {
            if alpha {
                return true;
            }
            continue;
        }
        p = past_blanks(b, p + 1);
        if !ac_starts_with_at(b, p, b"vec4") {
            continue;
        }
        p = past_blanks(b, p + 4);
        if b.get(p) == Some(&b'(') && !keeps_own(b, p + 1) {
            return true;
        }
    }
    false
}

/// Does `b` read the material's alpha, which carries an object's fade: `materialFrontDiffuse.a`, or the whole of it?
#[cfg_attr(verus_keep_ghost, verifier::external)]
fn reads_material_alpha(b: &[u8]) -> bool {
    let mut i = 0;
    while i < b.len() {
        if i > 0 && ac_is_ident_cont(b[i - 1]) || !ac_starts_with_at(b, i, MATERIAL) {
            i += 1;
            continue;
        }
        i += MATERIAL.len();
        if b.get(i).is_some_and(|&c| ac_is_ident_cont(c)) {
            continue;
        }
        let at = past_blanks(b, i);
        if b.get(at) != Some(&b'.') {
            return true;
        }
        let member = &b[past_blanks(b, at + 1)..];
        if member.iter().take(4).take_while(|&&c| ac_is_swizzle_char(c)).any(|&c| ac_is_alpha_swizzle_char(c)) {
            return true;
        }
    }
    false
}

/// Is the last argument of the constructor whose inside starts at `at` the colour's own alpha?
#[cfg_attr(verus_keep_ghost, verifier::external)]
fn keeps_own(b: &[u8], at: usize) -> bool {
    let (mut depth, mut from) = (1, at);
    for (i, &c) in b.iter().enumerate().skip(at) {
        match c {
            b'(' => depth += 1,
            b')' if depth == 1 => return is_own_alpha(&b[from..i]),
            b')' => depth -= 1,
            b',' if depth == 1 => from = i + 1,
            _ => {}
        }
    }
    false
}

#[cfg_attr(verus_keep_ghost, verifier::external)]
fn is_own_alpha(argument: &[u8]) -> bool {
    let member = argument.trim_ascii().strip_prefix(COLOUR).and_then(|r| r.trim_ascii_start().strip_prefix(b"."));
    member.is_some_and(|m| matches!(m.trim_ascii_start(), b"a" | b"w"))
}

#[cfg(test)]
mod tests {
    use super::ac_drops_fade;
    use alloc::format;
    use alloc::string::String;

    const OPEN: &str = "void main ()\n{\n\tFragmentColor = vec4(1.0);\n\tSetupStandardShaderInputs();\n";
    const CLOSE: &str = "\tApplyStandardShader();\n}\n";

    /// A `main` with `body` between the opener and the lighting call.
    fn between(body: &str) -> String {
        format!("{OPEN}{body}{CLOSE}")
    }

    #[test]
    fn a_stage_that_writes_its_alpha_outright_drops_the_fade() {
        let hair = "\tvec4 NormalTexel = texture2D(texUnit1, vTexCoords.xy);\n\tif (texture1Bound == 0)\n\t{\n\
                    \t\tNormalTexel = vec4(0.0, 0.0, 0.0, 1.0);\n\t}\n#if TLHAIR_ON\n\tfloat fAlpha = TLHair_EdgeAlpha(NormalTexel.a);\n\
                    #else\n\tfloat fAlpha = NormalTexel.a;\n#endif\n\tif (fAlpha < 0.2)\n\t{\n\t\tdiscard;\n\t}\n\
                    \tFragmentColor.a = fAlpha;\n";
        for body in [
            hair,
            "\tFragmentColor = vec4(FragmentColor.rgb, 1.0);\n",
            "\tFragmentColor . w = 0.5;\n",
            "\tFragmentColor=vec4(mix(vec3(0.0), FragmentColor.rgb, 0.5), max(FragmentColor.a, 0.5));\n",
        ] {
            assert!(ac_drops_fade(&between(body)), "{body}");
        }
        assert!(ac_drops_fade(&between(hair).replace("void main ()", "int notmain;\nvoid main( void )")));
    }

    #[test]
    fn a_write_that_carries_the_alpha_or_leaves_it_alone_keeps_the_fade() {
        for body in [
            "",
            "\tFragmentColor.a *= 0.5;\n",
            "\tFragmentColor = vec4(FragmentColor.rgb * 0.5, FragmentColor.a);\n",
            "\tFragmentColor = vec4( FragmentColor.rgb , FragmentColor . w );\n",
            "\tFragmentColor.rgb = vec3(0.5);\n\tif (FragmentColor.a == 1.0) { discard; }\n",
            "\tFragmentColor = CxTint(FragmentColor);\n\tmyFragmentColor.a = 0.5;\n\tFragmentColorOut.a = 0.5;\n",
        ] {
            assert!(!ac_drops_fade(&between(body)), "{body}");
        }
    }

    #[test]
    fn a_stage_that_hands_the_material_alpha_back_behind_the_light_keeps_the_fade() {
        let behind = |tail: &str| {
            format!("{OPEN}\tFragmentColor = vec4(c, 1.0);\n\tApplyStandardShader();\n{tail}}}\n")
        };
        for tail in [
            "\tgl_FragColor = vec4(FragmentColor.rgb, materialFrontDiffuse.a);\n",
            "\tgl_FragColor = FragmentColor;\n\tif (x) { gl_FragColor.a *= materialFrontDiffuse . w; }\n",
            "\tgl_FragColor = FragmentColor * materialFrontDiffuse;\n",
        ] {
            assert!(!ac_drops_fade(&behind(tail)), "{tail}");
        }
        for tail in [
            "\tgl_FragColor = FragmentColor;\n",
            "\tgl_FragColor = vec4(FragmentColor.rgb * materialFrontDiffuse.rgb, 0.5);\n",
            "\tgl_FragColor = vec4(FragmentColor.rgb, materialFrontDiffuseOwn.a);\n",
        ] {
            assert!(ac_drops_fade(&behind(tail)), "{tail}");
        }
    }

    #[test]
    fn a_write_outside_the_opener_and_the_lighting_call_drops_nothing() {
        for text in [
            // before the opener
            format!("void main ()\n{{\n\tFragmentColor = vec4(1.0);\n\tFragmentColor.a = 0.5;\n\tSetupStandardShaderInputs();\n{CLOSE}"),
            // behind the lighting call
            format!("{OPEN}\tApplyStandardShader();\n\tFragmentColor.a = 0.5;\n}}\n"),
            // no opener, no lighting call, a call inside a block, no main
            format!("void main ()\n{{\n\tFragmentColor = vec4(1.0);\n\tFragmentColor.a = 0.5;\n{CLOSE}"),
            format!("{OPEN}\tFragmentColor.a = 0.5;\n}}\n"),
            format!("{OPEN}\tFragmentColor.a = 0.5;\n\tif (texture0Bound == 1) {{ ApplyStandardShader(); }}\n}}\n"),
            "void notmain ()\n{\n}\n".into(),
            "void main ()\n{\n\tSetupStandardShaderInputs();\n".into(),
        ] {
            assert!(!ac_drops_fade(&text), "{text}");
        }
    }
}
