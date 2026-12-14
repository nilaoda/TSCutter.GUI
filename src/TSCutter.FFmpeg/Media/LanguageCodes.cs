using System.Collections.Frozen;
using System.Collections.Generic;

namespace TSCutter.FFmpeg.Media;

/// <summary>
/// ISO 639-1 两字母语言代码到 ISO 639-2 三字母代码（有术语代码时取术语代码 T，如 de → deu、zh → zho）的固定映射，
/// 不依赖 ICU、系统区域或线程文化。数据取自 ISO 639-2 注册机构（美国国会图书馆）代码表，经 Debian iso-codes
/// 的 data/iso_639-2.json（183 个现行代码）整理，并与 FFmpeg libavformat/avlanguage.c 及 .NET（ICU）的
/// CultureInfo.ThreeLetterISOLanguageName 逐条核对一致；另收 avlanguage.c 中已废止但旧文件仍会使用的 6 个代码。
/// </summary>
public static class LanguageCodes
{
    private static readonly FrozenDictionary<string, string> TwoToThree = new Dictionary<string, string>
    {
        ["aa"] = "aar", ["ab"] = "abk", ["ae"] = "ave", ["af"] = "afr", ["ak"] = "aka", ["am"] = "amh", ["an"] = "arg", ["ar"] = "ara",
        ["as"] = "asm", ["av"] = "ava", ["ay"] = "aym", ["az"] = "aze", ["ba"] = "bak", ["be"] = "bel", ["bg"] = "bul", ["bi"] = "bis",
        ["bm"] = "bam", ["bn"] = "ben", ["bo"] = "bod", ["br"] = "bre", ["bs"] = "bos", ["ca"] = "cat", ["ce"] = "che", ["ch"] = "cha",
        ["co"] = "cos", ["cr"] = "cre", ["cs"] = "ces", ["cu"] = "chu", ["cv"] = "chv", ["cy"] = "cym", ["da"] = "dan", ["de"] = "deu",
        ["dv"] = "div", ["dz"] = "dzo", ["ee"] = "ewe", ["el"] = "ell", ["en"] = "eng", ["eo"] = "epo", ["es"] = "spa", ["et"] = "est",
        ["eu"] = "eus", ["fa"] = "fas", ["ff"] = "ful", ["fi"] = "fin", ["fj"] = "fij", ["fo"] = "fao", ["fr"] = "fra", ["fy"] = "fry",
        ["ga"] = "gle", ["gd"] = "gla", ["gl"] = "glg", ["gn"] = "grn", ["gu"] = "guj", ["gv"] = "glv", ["ha"] = "hau", ["he"] = "heb",
        ["hi"] = "hin", ["ho"] = "hmo", ["hr"] = "hrv", ["ht"] = "hat", ["hu"] = "hun", ["hy"] = "hye", ["hz"] = "her", ["ia"] = "ina",
        ["id"] = "ind", ["ie"] = "ile", ["ig"] = "ibo", ["ii"] = "iii", ["ik"] = "ipk", ["io"] = "ido", ["is"] = "isl", ["it"] = "ita",
        ["iu"] = "iku", ["ja"] = "jpn", ["jv"] = "jav", ["ka"] = "kat", ["kg"] = "kon", ["ki"] = "kik", ["kj"] = "kua", ["kk"] = "kaz",
        ["kl"] = "kal", ["km"] = "khm", ["kn"] = "kan", ["ko"] = "kor", ["kr"] = "kau", ["ks"] = "kas", ["ku"] = "kur", ["kv"] = "kom",
        ["kw"] = "cor", ["ky"] = "kir", ["la"] = "lat", ["lb"] = "ltz", ["lg"] = "lug", ["li"] = "lim", ["ln"] = "lin", ["lo"] = "lao",
        ["lt"] = "lit", ["lu"] = "lub", ["lv"] = "lav", ["mg"] = "mlg", ["mh"] = "mah", ["mi"] = "mri", ["mk"] = "mkd", ["ml"] = "mal",
        ["mn"] = "mon", ["mr"] = "mar", ["ms"] = "msa", ["mt"] = "mlt", ["my"] = "mya", ["na"] = "nau", ["nb"] = "nob", ["nd"] = "nde",
        ["ne"] = "nep", ["ng"] = "ndo", ["nl"] = "nld", ["nn"] = "nno", ["no"] = "nor", ["nr"] = "nbl", ["nv"] = "nav", ["ny"] = "nya",
        ["oc"] = "oci", ["oj"] = "oji", ["om"] = "orm", ["or"] = "ori", ["os"] = "oss", ["pa"] = "pan", ["pi"] = "pli", ["pl"] = "pol",
        ["ps"] = "pus", ["pt"] = "por", ["qu"] = "que", ["rm"] = "roh", ["rn"] = "run", ["ro"] = "ron", ["ru"] = "rus", ["rw"] = "kin",
        ["sa"] = "san", ["sc"] = "srd", ["sd"] = "snd", ["se"] = "sme", ["sg"] = "sag", ["si"] = "sin", ["sk"] = "slk", ["sl"] = "slv",
        ["sm"] = "smo", ["sn"] = "sna", ["so"] = "som", ["sq"] = "sqi", ["sr"] = "srp", ["ss"] = "ssw", ["st"] = "sot", ["su"] = "sun",
        ["sv"] = "swe", ["sw"] = "swa", ["ta"] = "tam", ["te"] = "tel", ["tg"] = "tgk", ["th"] = "tha", ["ti"] = "tir", ["tk"] = "tuk",
        ["tl"] = "tgl", ["tn"] = "tsn", ["to"] = "ton", ["tr"] = "tur", ["ts"] = "tso", ["tt"] = "tat", ["tw"] = "twi", ["ty"] = "tah",
        ["ug"] = "uig", ["uk"] = "ukr", ["ur"] = "urd", ["uz"] = "uzb", ["ve"] = "ven", ["vi"] = "vie", ["vo"] = "vol", ["wa"] = "wln",
        ["wo"] = "wol", ["xh"] = "xho", ["yi"] = "yid", ["yo"] = "yor", ["za"] = "zha", ["zh"] = "zho", ["zu"] = "zul",
        // 已废止的 ISO 639-1 代码
        ["bh"] = "bih", ["in"] = "ind", ["iw"] = "heb", ["ji"] = "yid", ["jw"] = "jav", ["mo"] = "ron"
    }.ToFrozenDictionary();

    /// <summary>两字母代码（小写）对应的三字母代码；没有对应项时返回 false。</summary>
    public static bool TryGetThreeLetter(string twoLetter, out string threeLetter) =>
        TwoToThree.TryGetValue(twoLetter, out threeLetter!);
}
