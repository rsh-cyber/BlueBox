using System.Buffers.Binary;
using System.IO.Compression;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    internal const int MaxBytes = 64 * 1024 * 1024;
    internal const int MaxPixels = 16 * 1024 * 1024;
    private static readonly Dictionary<string, string> Owners = new()
    {
        ["PIZ"] = "ArcFormats|GameRes.Formats.AdvRun.PizFormat",
        ["IES"] = "ArcFormats|GameRes.Formats.BaseUnit.IesFormat",
        ["GRB"] = "ArcLegacy|GameRes.Formats.CrossNet.GrbFormat",
        ["MTL"] = "ArcFormats|GameRes.Formats.Zyx.MtlFormat",
        ["GR3"] = "ArcFormats|GameRes.Formats.NeXAS.GrpFormat",
        ["TGF"] = "ArcFormats|GameRes.Formats.Tactics.TgfFormat",
        ["RC8"] = "ArcFormats|GameRes.Formats.Majiro.Rc8Format",
        ["PMG"] = "ArcLegacy|GameRes.Formats.Image.PmgFormat",
        ["BCF"] = "ArcFormats|GameRes.Formats.Basil.BcfFormat",
        ["GCP"] = "ArcFormats|GameRes.Formats.Riddle.GcpFormat",
        ["GRX"] = "ArcFormats|GameRes.Formats.UMeSoft.GrxFormat",
        ["MGX/IMAGE"] = "ArcFormats|GameRes.Formats.UMeSoft.MgxFormat",
        ["SGX"] = "ArcFormats|GameRes.Formats.UMeSoft.SgxFormat",
        ["GFB"] = "ArcFormats|GameRes.Formats.Gpk2.GfbFormat",
        ["GPC/UCOM"] = "ArcFormats|GameRes.Formats.Ucom.GpcFormat",
        ["RSG"] = "ArcLegacy|GameRes.Formats.RSystem.RsgFormat",
        ["CGD"] = "ArcFormats|GameRes.Formats.GameSystem.CgdFormat",
        ["MGO"] = "ArcLegacy|GameRes.Formats.Melody.MgoFormat",
        ["NGC"] = "ArcLegacy|GameRes.Formats.Brownie.NgcFormat",
        ["MRL"] = "ArcLegacy|GameRes.Formats.Artel.MrlFormat",
        ["XMG"] = "ArcFormats|GameRes.Formats.Ikura.XmgFormat",
        ["ARGB"] = "ArcFormats|GameRes.Formats.Qlie.ArgbFormat",
        ["S5I"] = "ArcFormats|GameRes.Formats.Rugp.S5iFormat",
        ["BGI"] = "ArcFormats|GameRes.Formats.BGI.BgiFormat",
        ["B5"] = "ArcFormats|GameRes.Formats.CsWare.B5Format",
        ["VRS/DO"] = "ArcFormats|GameRes.Formats.Ikura.DoFormat",
        ["GGS"] = "ArcFormats|GameRes.Formats.Ikura.GgsFormat",
        ["YGP"] = "ArcFormats|GameRes.Formats.Ikura.YgpFormat",
        ["HHP"] = "ArcLegacy|GameRes.Formats.MayBeSoft.HhpFormat",
        ["DAR"] = "ArcLegacy|GameRes.Formats.Uran.DarFormat",
        ["GEM"] = "ArcLegacy|GameRes.Formats.Wing.GemFormat",
        ["BPE"] = "ArcLegacy|GameRes.Formats.QSoft.BpeFormat",
        ["LZS"] = "ArcFormats|GameRes.Formats.Misc.LzsFormat",
        ["YKG"] = "ArcFormats|GameRes.Formats.Yuka.YkgFormat",
        ["IMG/BMP"] = "ArcFormats|GameRes.Formats.Lilim.ImgBmpFormat",
        ["IMG/PNG"] = "ArcFormats|GameRes.Formats.Lilim.ImgPngFormat",
        ["MD"] = "ArcLegacy|GameRes.Formats.Mina.MdFormat",
        ["CSF"] = "ArcLegacy|GameRes.Formats.Eye.CsfFormat",
        ["GRD"] = "ArcFormats|GameRes.Formats.Silky.GrdFormat",
        ["PBM"] = "ArcFormats|GameRes.Formats.Nekopunch.PbmFormat",
        ["BMP/ADVG"] = "ArcLegacy|GameRes.Formats.AdvgSys.AdvgFormat",
        ["BM_"] = "ArcFormats|GameRes.Formats.Bm_Format",
        ["ZBM"] = "ArcFormats|GameRes.Formats.Crowd.ZbmFormat",
        ["BMP/IKE"] = "ArcLegacy|GameRes.Formats.UMeSoft.IkeFormat",
        ["BMP/NNNN"] = "ArcFormats|GameRes.Formats.Mokopro.NNNNBmpFormat",
        ["GRA/VS"] = "ArcFormats|GameRes.Formats.Kurumi.GraFormat",
        ["PMP"] = "ArcFormats|GameRes.Formats.ScenePlayer.PmpFormat",
        ["KGP"] = "ArcFormats|GameRes.Formats.KScript.KgpFormat",
        ["NCL"] = "ArcLegacy|GameRes.Formats.Powerd.NclFormat",
        ["BMP/CP"] = "ArcFormats|GameRes.Formats.BellDa.CpFormat",
        ["SCP"] = "ArcFormats|GameRes.Formats.Scoop.ScpFormat",
        ["GTO"] = "ArcLegacy|GameRes.Formats.Yaneurao.GtoFormat",
        ["GGP"] = "ArcFormats|GameRes.Formats.Ikura.GgpFormat",
        ["GGA"] = "ArcFormats|GameRes.Formats.Ikura.GgaFormat",
        ["GRP"] = "ArcFormats|GameRes.Formats.Amaterasu.GrpFormat",
        ["BGRA"] = "ArcFormats|GameRes.Formats.G2.BgraFormat",
        ["IMG/HF"] = "ArcLegacy|GameRes.Formats.HillField.ImgFormat",
        ["PIC/SPRITE"] = "ArcFormats|GameRes.Formats.Sprite.PicFormat",
        ["PTI"] = "ArcFormats|GameRes.Formats.Misc.PtiFormat",
        ["JPX"] = "ArcLegacy|GameRes.Formats.Saiki.JpxFormat",
        ["Saiki.BMX"] = "ArcLegacy|GameRes.Formats.Saiki.BmxFormat",
        ["TIG"] = "ArcFormats|GameRes.Formats.Slg.TigFormat",
        ["TIC"] = "ArcFormats|GameRes.Formats.Slg.TicFormat",
        ["GAM"] = "ArcLegacy|GameRes.Formats.ProjectMu.GamFormat",
        ["EXP/CLIO"] = "ArcLegacy|GameRes.Formats.Clio.ExpFormat",
        ["LGF"] = "ArcFormats|GameRes.Formats.Leaf.LgfFormat",
        ["KGR"] = "ArcLegacy|GameRes.Formats.ProjectMyu.KgrFormat",
        ["GPD/ANKH"] = "ArcFormats|GameRes.Formats.Ankh.GpdFormat",
        ["MSK/ANKH"] = "ArcFormats|GameRes.Formats.Ankh.MskFormat",
        ["GPD"] = "ArcFormats|GameRes.Formats.Antique.GpdFormat",
        ["OPF"] = "ArcFormats|GameRes.Formats.HCSystem.OpfFormat",
        ["BPD"] = "ArcLegacy|GameRes.Formats.PineSoft.BpdFormat",
        ["FB"] = "ArcLegacy|GameRes.Formats.Akatombo.FbFormat",
        ["PCG"] = "ArcFormats|GameRes.Formats.Parsley.PcgFormat",
        ["NBMP"] = "ArcLegacy|GameRes.Formats.WestGate.NbmpFormat",
        ["GR2"] = "ArcFormats|GameRes.Formats.AdvSys.Gr2Format",
        ["GR2/Pola"] = "ArcFormats|GameRes.Formats.AdvSys.PolaFormat",
        ["HTF"] = "ArcLegacy|GameRes.Formats.Jam.HtfFormat",
        ["GDF/BMP"] = "ArcLegacy|GameRes.Formats.Mink.DatFormat",
        ["ALP/GAMESYSTEM"] = "ArcFormats|GameRes.Formats.GameSystem.AlpFormat",
        ["TEXB"] = "ArcFormats|GameRes.Formats.GameSystem.TexbFormat",
        ["CBF/MA"] = "ArcLegacy|GameRes.Formats.Hmp.CbfFormat",
        ["G24A"] = "ArcLegacy|GameRes.Formats.Sceplayer.G24AFormat",
        ["G2408A"] = "ArcLegacy|GameRes.Formats.Sceplayer.G2408Format",
        ["RMT"] = "ArcFormats|GameRes.Formats.Elf.RmtFormat",
        ["PGX"] = "ArcFormats|GameRes.Formats.Glib2.PgxFormat",
        ["KG"] = "ArcFormats|GameRes.Formats.Interheart.KgFormat",
        ["GT/ApplePie"] = "ArcLegacy|GameRes.Formats.ApplePie.GtFormat",
        ["GR1/LUVL"] = "ArcLegacy|GameRes.Formats.AnotherRoom.Gr1Format",
        ["CGD/CARRIERE"] = "ArcFormats|GameRes.Formats.Carriere.CgdFormat",
        ["GRA/KURUMI"] = "ArcLegacy|GameRes.Formats.Kurumi.GraFormat",
        ["HBM"] = "ArcFormats|GameRes.Formats.Rits.HbmFormat",
        ["RMSK/SILKY'S"] = "ArcFormats|GameRes.Formats.Silky.RmskFormat",
        ["CB"] = "ArcFormats|GameRes.Formats.Seraphim.SeraphCbImage",
        ["CF"] = "ArcFormats|GameRes.Formats.Seraphim.SeraphCfImage",
        ["CT"] = "ArcFormats|GameRes.Formats.Seraphim.SeraphCtImage",
        ["CX"] = "ArcFormats|GameRes.Formats.Seraphim.SeraphCxImage",
        ["WCG"] = "ArcFormats|GameRes.Formats.Liar.WcgFormat",
        ["MG2"] = "ArcFormats|GameRes.Formats.Valkyria.Mg2Format",
        ["G00/JPEG"] = "ArcFormats|GameRes.Formats.RealLive.G00JpegFormat",
        ["RPGMVP"] = "ArcExtra|GameRes.Formats.RPGMaker.RpgmvpFormat",
        ["TIFF"] = "GameRes|GameRes.TifFormat",
        ["IES/RAW"] = "ArcFormats|GameRes.Formats.BaseUnit.IesRawFormat",
        ["GAX"] = "ArcFormats|GameRes.Formats.Crowd.GaxFormat",
        ["RBP"] = "ArcLegacy|GameRes.Formats.Dice.RbpFormat",
        ["PNG/RC4"] = "ArcFormats|GameRes.Formats.Dogenzaka.Rc4PngFormat",
        ["HIP"] = "ArcFormats|GameRes.Formats.Elf.HipFormat",
        ["GPX"] = "ArcFormats|GameRes.Formats.Elf.GpxFormat",
        ["EPEG"] = "ArcFormats|GameRes.Formats.Softpal.EpegFormat",
        ["SGF/SOLFA"] = "ArcFormats|GameRes.Formats.Solfa.SgfImageFormat",
        ["PAC/PLANTECH/IMAGE"] = "ArcLegacy|GameRes.Formats.PlanTech.PacFormat",
        ["HIZ"] = "ArcFormats|GameRes.Formats.Elf.HizFormat",
        ["FG/FWGI"] = "ArcFormats|GameRes.Formats.FrontWing.FwgiFormat",
        ["GsPIC"] = "ArcFormats|GameRes.Formats.Gs.PicFormat",
        ["RED"] = "ArcLegacy|GameRes.Formats.Ocarina.RedFormat",
        ["BMP/PISCKISS"] = "ArcLegacy|GameRes.Formats.Pisckiss.Bm1Format",
        ["Silky.MFG"] = "ArcFormats|GameRes.Formats.Silky.MfgFormat",
        ["BPIC"] = "ArcFormats|GameRes.Formats.Softpal.BpicFormat",
        ["DTL/SOHFU"] = "ArcFormats|GameRes.Formats.Sohfu.DtlFormat",
        ["DTLC/SOHFU"] = "ArcFormats|GameRes.Formats.Sohfu.DtlcFormat",
        ["DBM"] = "ArcFormats|GameRes.Formats.SysD.DbmFormat",
        ["CFP/REB2"] = "ArcFormats|GameRes.Formats.Tail.Cfp2Format",
        ["CFP"] = "ArcFormats|GameRes.Formats.Tail.CfpFormat",
        ["ZAW"] = "ArcFormats|GameRes.Formats.VnEngine.ZawFormat",
        ["BM_/ZONE"] = "ArcLegacy|GameRes.Formats.Zone.Bm_Format",
        ["PGD/00_C"] = "ArcFormats|GameRes.Formats.Softpal.Pgd00Format",
        ["PGD/11_C"] = "ArcFormats|GameRes.Formats.Softpal.Pgd11Format",
        ["PGD/TGA"] = "ArcFormats|GameRes.Formats.Softpal.PgdTgaFormat",
        ["HG2"] = Hg2Image.ImageOwner,
        ["AJP"] = "ArcFormats|GameRes.Formats.AliceSoft.AjpFormat",
        ["QNT"] = "ArcFormats|GameRes.Formats.AliceSoft.QntFormat",
        ["TX"] = "ArcFormats|GameRes.Formats.DigitalWorks.TxFormat",
        ["ANT"] = "ArcFormats|GameRes.Formats.Ego.AntFormat",
        ["G24"] = "ArcFormats|GameRes.Formats.Elf.G24Format",
        ["GP8"] = "ArcFormats|GameRes.Formats.Elf.Gp8Format",
        ["MSK/AI5"] = "ArcFormats|GameRes.Formats.Elf.MskFormat",
        ["MWP"] = "ArcFormats|GameRes.Formats.Emic.MwpFormat",
        ["FGP"] = "ArcLegacy|GameRes.Formats.FazeX.FgpFormat",
        ["GRP/HERB"] = "ArcLegacy|GameRes.Formats.Herb.GrpFormat",
        ["GP1"] = "ArcLegacy|GameRes.Formats.Mermaid.Gp1Format",
        ["RBM"] = "ArcLegacy|GameRes.Formats.Mutation.RbmFormat",
        ["YPF/NABE"] = "ArcLegacy|GameRes.Formats.Nabe.YpfFormat",
        ["IGF"] = "ArcFormats|GameRes.Formats.Silky.IgfFormat",
        ["BTN/SUR"] = "ArcFormats|GameRes.Formats.Tama.BtnFormat",
        ["SUR"] = "ArcFormats|GameRes.Formats.Tama.SurFormat",
        ["YGA"] = "ArcLegacy|GameRes.Formats.Yaneurao.YgaFormat",
        ["BM2"] = "ArcLegacy|GameRes.Formats.Aaru.Bm2Format",
        ["BBM"] = "ArcFormats|GameRes.Formats.BlueGale.BbmFormat",
        ["ZBM/BLUEGALE"] = "ArcFormats|GameRes.Formats.BlueGale.ZbmFormat",
        ["NG3"] = "ArcFormats|GameRes.Formats.Basil.Ng3Format",
        ["GPS"] = "ArcFormats|GameRes.Formats.Abel.GpsFormat",
        ["CBF"] = "ArcFormats|GameRes.Formats.Abel.CbfFormat",
        ["AO/KAGUYA"] = "ArcFormats|GameRes.Formats.Kaguya.AoFormat",
        ["APS"] = "ArcFormats|GameRes.Formats.Kaguya.ApsFormat",
        ["APS3"] = "ArcFormats|GameRes.Formats.Kaguya.Aps3Format",
        ["TBL/PAN"] = "ArcLegacy|GameRes.Formats.Pan.TblFormat",
        ["FRM"] = "ArcLegacy|GameRes.Formats.Logg.FrmFormat",
        ["CP3"] = "ArcFormats|GameRes.Formats.Seraphim.Cp3Format",
        ["MSK0"] = "ArcFormats|GameRes.Formats.Purple.MskFormat",
        ["WMK"] = "ArcFormats|GameRes.Formats.Cocktail.WmkFormat",
        ["KSL"] = "ArcFormats|GameRes.Formats.KScript.KslFormat",
        ["CWD"] = "ArcFormats|GameRes.Formats.Crowd.CwdFormat",
        ["WBM/HYPATIA"] = "ArcFormats|GameRes.Formats.Hypatia.WbmFormat",
        ["MSK/G16"] = "ArcFormats|GameRes.Formats.Elf.Msk16Format",
        ["ALP/BeF"] = "ArcLegacy|GameRes.Formats.Hmp.AlpFormat",
        ["ARD"] = "ArcLegacy|GameRes.Formats.Acme.ArdFormat",
        ["MBP"] = "ArcLegacy|GameRes.Formats.Hmp.MbpFormat",
        ["BC"] = "ArcFormats|GameRes.Formats.Will.BcFormat",
        ["GRP/CHERRY"] = "ArcFormats|GameRes.Formats.Cherry.GrpFormat",
        ["GRP/CHERRY3"] = "ArcFormats|GameRes.Formats.Cherry.Grp3Format",
        ["GRP/ENC"] = "ArcFormats|GameRes.Formats.Cherry.GrpEncFormat",
        ["XTX"] = "ArcFormats|GameRes.Formats.Cri.XtxFormat",
        ["MAL"] = "ArcFormats|GameRes.Formats.Valkyria.MalFormat",
        ["WM2"] = "ArcFormats|GameRes.Formats.FC01.Wm2Format",
        ["HOT"] = "ArcLegacy|GameRes.Formats.Hdl.HotFormat",
        ["SFG"] = "ArcLegacy|GameRes.Formats.AlphaSystem.SfgFormat",
        ["THP"] = "ArcLegacy|GameRes.Formats.Prime.ThpFormat",
        ["TEX/SZDD"] = "ArcLegacy|GameRes.Formats.System21.TexFormat",
        ["ALP/MEGU"] = "ArcFormats|GameRes.Formats.Megu.AlpFormat",
        ["UNH"] = "ArcLegacy|GameRes.Formats.MyHarvest.UnhFormat",
        ["LPG"] = "ArcFormats|GameRes.Formats.Kogado.LpgFormat",
        ["LSG"] = "ArcFormats|GameRes.Formats.Kogado.LsgFormat",
        ["Uran.NclImage"] = "ArcLegacy|GameRes.Formats.Uran.NclFormat",
        ["IMA"] = "ArcLegacy|GameRes.Formats.HillField.ImaFormat",
        ["IBM/ICE"] = "ArcFormats|GameRes.Formats.Ice.IbmFormat",
        ["SPC/Xbox360"] = "ArcFormats|GameRes.Formats.Cri.SpcFormat",
        ["AMAP"] = "ArcFormats|GameRes.Formats.Tanuki.AmapFormat",
        ["BIZ/2"] = "ArcLegacy|GameRes.Formats.Adviz.Biz2Format",
        ["CBM"] = "ArcLegacy|GameRes.Formats.KeroQ.CbmFormat",
        ["CLM"] = "ArcFormats|GameRes.Formats.FC01.ClmFormat",
        ["GR"] = "ArcFormats|GameRes.Formats.Eagls.GrFormat",
        ["GRA"] = "ArcFormats|GameRes.Formats.MnoViolet.GraFormat",
        ["DIF/MnV"] = "ArcFormats|GameRes.Formats.MnoViolet.DifFormat",
        ["PT1"] = "ArcFormats|GameRes.Formats.Ffa.Pt1Format",
        ["ELG"] = "ArcFormats|GameRes.Formats.Lucifen.ElgFormat",
        ["DRG"] = "ArcFormats|GameRes.Formats.Ikura.DrgFormat",
        ["ED8"] = "ArcFormats|GameRes.Formats.AdPack.Ed8Format",
        ["EDT"] = "ArcFormats|GameRes.Formats.AdPack.EdtFormat",
        ["GTX"] = "ArcFormats|GameRes.Formats.MicroVision.GpcFormat",
        ["MTG"] = "ArcLegacy|GameRes.Formats.Asura.MtgFormat",
        ["NGP"] = "ArcFormats|GameRes.Formats.Nags.NgpFormat",
        ["SYG"] = "ArcFormats|GameRes.Formats.WestVision.SygFormat",
        ["TB1"] = "ArcFormats|GameRes.Formats.TinkerBell.Tb1Format",
        ["TIL"] = "ArcFormats|GameRes.Formats.FC01.TilFormat",
        ["TIM/SLG"] = "ArcFormats|GameRes.Formats.Slg.TimFormat",
        ["WBI"] = "ArcLegacy|GameRes.Formats.Tobe.WbiFormat",
        ["BET"] = "ArcLegacy|GameRes.Formats.System21.BetFormat",
        ["BET/SZDD"] = "ArcLegacy|GameRes.Formats.System21.LzBetFormat",
        ["BGD"] = "ArcFormats|GameRes.Formats.GameSystem.BgdFormat",
        ["BIZ"] = "ArcLegacy|GameRes.Formats.Adviz.BizFormat",
        ["GIZ"] = "ArcLegacy|GameRes.Formats.Adviz.Giz3Format",
        ["GIZ/2"] = "ArcLegacy|GameRes.Formats.Adviz.GizFormat",
        ["PDT/UK2"] = "ArcLegacy|GameRes.Formats.AyPio.PdtFormat",
        ["PDT/5"] = "ArcLegacy|GameRes.Formats.AyPio.Pdt5Format",
        ["PDT/BMP"] = "ArcLegacy|GameRes.Formats.AyPio.PdtBmpFormat",
        ["MAG/MAKI02"] = "ArcFormats|GameRes.Formats.Otemoto.MagFormat",
        ["FCB"] = "ArcFormats|GameRes.Formats.CaramelBox.FcbFormat",
        ["CRX"] = "ArcFormats|GameRes.Formats.Circus.CrxFormat",
        ["DCF"] = "ArcFormats|GameRes.Formats.AliceSoft.DcfFormat",
        ["CRXD"] = "ArcFormats|GameRes.Formats.Circus.CrxdFormat",
        ["IPT"] = "ArcExtra|GameRes.Formats.Artemis.IptFormat",
        ["ISG"] = "ArcFormats|GameRes.Formats.ISM.IsgFormat",
        ["AGF"] = "ArcFormats|GameRes.Formats.Eushully.AgfFormat",
        ["SGF"] = "ArcFormats|GameRes.Formats.Eternity.SgfFormat",
        ["GH"] = "ArcFormats|GameRes.Formats.Succubus.GhFormat",
        ["BSG"] = "ArcFormats|GameRes.Formats.Bishop.BsgFormat",
        ["GD/C4"] = "ArcFormats|GameRes.Formats.C4.GdFormat",
        ["GD/XEX"] = "ArcFormats|GameRes.Formats.C4.XexGdFormat",
        ["BMD"] = "ArcFormats|GameRes.Formats.BlackRainbow.BmdFormat",
        ["PIC/GROCER"] = "ArcLegacy|GameRes.Formats.Grocer.PicFormat",
        ["GWD"] = "ArcFormats|GameRes.Formats.AdvSys.GwdFormat",
        ["GPC/PC98"] = "ArcLegacy|GameRes.Formats.Adv98.GpcFormat",
        ["KGF"] = "ArcFormats|GameRes.Formats.Cadath.KgfFormat",
        ["PSD"] = "ArcFormats|GameRes.Formats.Adobe.PsdFormat",
        ["DZI"] = "ArcFormats|GameRes.Formats.Malie.DziFormat",
        ["DPO"] = "ArcFormats|GameRes.Formats.JamCreation.DpoFormat",
        ["ACG"] = "ArcFormats|GameRes.Formats.Megu.AgFormat",
        ["MAG"] = "ArcFormats|GameRes.Formats.Banana.MagFormat",
        ["SPD"] = "ArcFormats|GameRes.Formats.TopCat.SpdFormat",
        ["DGC"] = "ArcFormats|GameRes.Formats.Dac.DgcFormat",
        ["GSA"] = "ArcFormats|GameRes.Formats.Bishop.GsaFormat",
        ["CGD/KTOOL"] = "ArcLegacy|GameRes.Formats.KApp.CgdKToolFormat",
        ["BPA"] = "ArcLegacy|GameRes.Formats.Liddell.BpaFormat",
        ["MCG"] = "ArcFormats|GameRes.Formats.FC01.McgFormat",
        ["PMS"] = "ArcFormats|GameRes.Formats.AliceSoft.PmsFormat",
        ["PIC/SOFTPAL"] = "ArcFormats|GameRes.Formats.Softpal.PicFormat",
        ["MCG/MEBIUS"] = "ArcFormats|GameRes.Formats.Mebius.McgFormat",
        ["GSS"] = "ArcLegacy|GameRes.Formats.Ags32i.GssFormat",
        ["CII"] = "ArcLegacy|GameRes.Formats.Uncanny.CiiFormat",
        ["CP2"] = "ArcLegacy|GameRes.Formats.Aquarium.Cp2Format",
        ["SPL"] = "ArcFormats|GameRes.Formats.Zyx.SplFormat",
        ["KGD"] = "ArcLegacy|GameRes.Formats.KeroQ.KgdFormat",
        ["PRS"] = "ArcFormats|GameRes.Formats.Marble.PrsFormat",
        ["GRC"] = "ArcFormats|GameRes.Formats.Jikkenshitsu.GrcFormat",
        ["GRD/SJ"] = "ArcFormats|GameRes.Formats.Jikkenshitsu.GrdFormat",
        ["DAT/SPEED"] = "ArcFormats|GameRes.Formats.Jikkenshitsu.SpDatFormat",
        ["BPC"] = "ArcFormats|GameRes.Formats.CsWare.BpcFormat",
        ["BMP/uGOS"] = "ArcFormats|GameRes.Formats.uGOS.DetBmpFormat",
        ["TXT/uGOS"] = "ArcFormats|GameRes.Formats.uGOS.TxtFormat",
        [CsWareGdtKey] = "ArcFormats|GameRes.Formats.CsWare.GdtFormat",
        ["GDT"] = "ArcLegacy|GameRes.Formats.Pochette.GdtFormat",
        ["FG/FWEI"] = "ArcFormats|GameRes.Formats.FrontWing.FweiFormat",
        ["LMG"] = "ArcLegacy|GameRes.Formats.CottonClub.LmgFormat",
        ["EGN"] = "ArcFormats|GameRes.Formats.Unknown.EgnFormat",
        ["SWG"] = "ArcLegacy|GameRes.Formats.SplushWave.SwgFormat",
        ["BJR"] = "ArcFormats|GameRes.Formats.Leaf.BjrFormat",
        ["CHD"] = "ArcFormats|GameRes.Formats.Forest.ChdFormat",
        ["DZP"] = "ArcLegacy|GameRes.Formats.Force.DzpFormat",
        ["HMP"] = "ArcFormats|GameRes.Formats.Interheart.HmpFormat",
        ["KGD1"] = "ArcLegacy|GameRes.Formats.KeroQ.Kgd1Format",
        ["PB00"] = "ArcFormats|GameRes.Formats.Mixwill.Pb00Format",
        ["PRS/YP"] = "ArcFormats|GameRes.Formats.DarkNiteSystem.YpFormat",
        ["RAD/RINA"] = "ArcLegacy|GameRes.Formats.Rina.RadFormat",
        ["TRI"] = "ArcFormats|GameRes.Formats.Triangle.TriFormat",
        ["YCG"] = "ArcFormats|GameRes.Formats.YuRis.YcgFormat",
        ["CGD/SPIEL"] = "ArcLegacy|GameRes.Formats.KApp.CgdSpielFormat",
        ["IPF"] = "ArcFormats|GameRes.Formats.TechnoBrain.IpfFormat",
        ["S25"] = "ArcFormats|GameRes.Formats.ShiinaRio.S25Format",
        ["TAN"] = "ArcFormats|GameRes.Formats.Ikura.TanFormat",
        ["TLG"] = "ArcFormats|GameRes.Formats.KiriKiri.TlgFormat",
        ["BMP/RLE"] = "ArcFormats|GameRes.Formats.Interheart.BmpRleFormat",
        ["CWL"] = "ArcFormats|GameRes.Formats.Crowd.CwlFormat",
        ["DPNG"] = "ArcFormats|GameRes.Formats.Qlie.DpngFormat",
        ["IAR/IMAGE"] = "ArcFormats|GameRes.Formats.Sas5.IarFormat",
        ["JMG"] = "ArcLegacy|GameRes.Formats.James.JmgFormat",
        ["K2"] = "ArcLegacy|GameRes.Formats.Gsx.K2Format",
        ["MG1"] = "ArcLegacy|GameRes.Formats.Mermaid.MgFormat",
        ["MGR"] = "ArcFormats|GameRes.Formats.Propeller.MgrFormat",
        ["UTAGE"] = "ArcFormats|GameRes.Formats.Unity.Utage.UtageFormat",
        ["XL24"] = "ArcFormats|GameRes.Formats.Terios.Xl24Format",
        ["AN1"] = "ArcLegacy|GameRes.Formats.Discovery.An1Format",
        ["DES98"] = "ArcLegacy|GameRes.Formats.Desire.DesFormat",
        ["DPC"] = "ArcLegacy|GameRes.Formats.Desire.DpcFormat",
        ["G/SYSTEM98"] = "ArcLegacy|GameRes.Formats.System98.GFormat",
        ["GRA/TIARE"] = "ArcLegacy|GameRes.Formats.Tiare.GraFormat",
        ["PR1"] = "ArcLegacy|GameRes.Formats.Discovery.Pr1Format",
        ["UG"] = "ArcLegacy|GameRes.Formats.Ucom.UgFormat",
        ["PRT"] = "ArcFormats|GameRes.Formats.Kid.PrtFormat",
        ["CMP/ARK"] = "ArcLegacy|GameRes.Formats.Ark.CmpFormat",
        ["ABM"] = "ArcFormats|GameRes.Formats.Lilim.AbmFormat",
        ["MNG"] = "ArcFormats|GameRes.Formats.MngFormat",
        ["IMGD/WAG"] = "ArcFormats|GameRes.Formats.Hexenhaus.ImgdFormat",
        ["PKT/DM"] = "ArcLegacy|GameRes.Formats.DigitalMonkey.PktFormat",
        ["CTF"] = "ArcLegacy|GameRes.Formats.Unknown.CtfFormat",
        ["WIP"] = "ArcFormats|GameRes.Formats.Will.WipFormat",
        ["CHR"] = "ArcFormats|GameRes.Formats.GameSystem.ChrFormat",
        ["B/ABMP6"] = "ArcFormats|GameRes.Formats.Qlie.AbmpFormat",
        ["SG"] = "ArcFormats|GameRes.Formats.Ivory.SgFormat",
        ["MOE"] = "ArcFormats|GameRes.Formats.Ivory.MoeFormat",
        ["MOE/MMD"] = "ArcFormats|GameRes.Formats.Ivory.MmdFormat",
        ["IAF"] = "ArcFormats|GameRes.Formats.Triangle.IafFormat",
        ["ZIT"] = "ArcFormats|GameRes.Formats.Silky.ZitFormat",
        ["CHR/TIGERMAN"] = "ArcLegacy|GameRes.Formats.Tigerman.ChrFormat",
        ["AP"] = "ArcFormats|GameRes.Formats.Kaguya.ApFormat",
        ["AP-0"] = "ArcFormats|GameRes.Formats.Kaguya.Ap0Format",
        ["AP-2"] = "ArcFormats|GameRes.Formats.Kaguya.Ap2Format",
        ["AP-3"] = "ArcFormats|GameRes.Formats.Kaguya.Ap3Format",
        ["C24"] = "ArcFormats|GameRes.Formats.Foster.C24Format",
        ["C25"] = "ArcFormats|GameRes.Formats.Foster.C25Format",
        ["ACD"] = "ArcFormats|GameRes.Formats.FC01.AcdFormat",
        ["DDS"] = "ArcFormats|GameRes.Formats.DirectDraw.DdsFormat",
        ["MGD/NSystem"] = "ArcFormats|GameRes.Formats.NSystem.MgdFormat",
        ["AGF/AOI"] = "ArcFormats|GameRes.Formats.Aoi.AgfFormat",
        ["ALB"] = "ArcFormats|GameRes.Formats.Slg.AlbFormat",
        ["AKB"] = "ArcFormats|GameRes.Formats.Silky.AkbFormat",
        ["CM/MAI"] = "ArcFormats|GameRes.Formats.MAI.CmFormat",
        ["AM/MAI"] = "ArcFormats|GameRes.Formats.MAI.AmFormat",
        ["MSK/MAI"] = "ArcFormats|GameRes.Formats.MAI.MaskFormat",
        ["EXT"] = "ArcFormats|GameRes.Formats.FrontierWorks.ExtFormat",
        ["NMT"] = "ArcFormats|GameRes.Formats.NipponIchi.NmtFormat",
        ["PXL"] = "ArcLegacy|GameRes.Formats.PenguinWorks.PxlFormat",
        ["KBM"] = "ArcLegacy|GameRes.Formats.Ruri.KbmFormat",
        ["GP/EUSHULLY"] = "ArcFormats|GameRes.Formats.Eushully.GpFormat",
        ["KTX"] = "ArcFormats|GameRes.Formats.KtxFormat",
        ["TIM"] = "ArcFormats|GameRes.Formats.Sony.TimFormat",
        ["GIM"] = "ArcFormats|GameRes.Formats.Psp.GimFormat",
        ["TIM2/PS2 compressed"] = "ArcFormats|GameRes.Formats.DigitalWorks.TM2ArkFormat",
        ["KLZ/KID PS2 compressed TIM2"] = "ArcFormats|GameRes.Formats.Kid.KlzFormat",
        ["LBG/PS2-SPC"] = "ArcFormats|GameRes.Formats.Kid.LbgFormat",
        ["SPC/PS2"] = "ArcFormats|GameRes.Formats.Kid.SpcFormat",
        [MagesConsoleTexture] = "ArcFormats|GameRes.Formats.MAGES.BinFormat",
        ["RCT"] = "ArcFormats|GameRes.Formats.Majiro.RctFormat",
        ["LAG"] = "ArcFormats|GameRes.Formats.Strikes.LagFormat",
        ["K4"] = "ArcLegacy|GameRes.Formats.Gsx.K4Format",
        ["MI2"] = "ArcLegacy|GameRes.Formats.Mapl.Mi2Format",
        ["MIA"] = "ArcLegacy|GameRes.Formats.Miami.MiaFormat",
        ["MAI/IZUMI"] = "ArcLegacy|GameRes.Formats.Izumi.Mai2Format",
        ["MI3"] = "ArcLegacy|GameRes.Formats.Izumi.Mai3Format",
        ["NCG"] = "ArcLegacy|GameRes.Formats.Nekotaro.NcgFormat",
        ["GCMP"] = "ArcLegacy|GameRes.Formats.Nekotaro.GCmpFormat",
        ["TCZ"] = "ArcLegacy|GameRes.Formats.Ponytail.TczFormat",
        ["TSZ"] = "ArcLegacy|GameRes.Formats.Ponytail.TszFormat",
        ["LFG"] = "ArcFormats|GameRes.Formats.Leaf.LfgFormat",
        ["GRD/TMR-HIRO"] = "ArcFormats|GameRes.Formats.TmrHiro.GrdFormat",
        ["TPGF"] = "ArcLegacy|GameRes.Formats.Types.TpgFormat",
        ["GAL"] = "ArcFormats|GameRes.Formats.LiveMaker.GalFormat",
        ["GAL/X200"] = "ArcFormats|GameRes.Formats.LiveMaker.GalXFormat",
        ["GRP/BROCCOLI"] = "ArcLegacy|GameRes.Formats.Broccoli.GrpFormat",
        ["ATX"] = "ArcExtra|GameRes.Formats.CatSystem.AtxFormat",
        ["YDG"] = "ArcFormats|GameRes.Formats.YuRis.YdgFormat",
        ["EPA"] = "ArcFormats|GameRes.Formats.Pajamas.EpaFormat",
        ["CLS"] = "ArcFormats|GameRes.Formats.Lambda.ClsFormat",
        ["CGF/CADATH"] = "ArcFormats|GameRes.Formats.Cadath.CgfFormat",
        ["CWP"] = "ArcFormats|GameRes.Formats.Crowd.CwpFormat",
        ["BIP"] = "ArcFormats|GameRes.Formats.Cri.BipFormat",
        ["DREF"] = "ArcFormats|GameRes.Formats.Emote.DrefFormat",
        ["RIP"] = "ArcFormats|GameRes.Formats.Rugp.RipFormat",
        ["BMP/FD"] = "ArcLegacy|GameRes.Formats.Mink.FdFormat",
        ["G"] = "ArcLegacy|GameRes.Formats.HyperWorks.GFormat",
        ["I24"] = "ArcLegacy|GameRes.Formats.HyperWorks.I24Format",
        ["PIC/NP"] = "ArcLegacy|GameRes.Formats.Paprika.NpFormat",
        ["ABC"] = "ArcLegacy|GameRes.Formats.Sarang.AbcFormat",
        ["PICT/MAC"] = "ArcFormats|GameRes.Formats.Apple.PictFormat",
        ["BMP/FC"] = "ArcLegacy|GameRes.Formats.Mink.FcFormat",
        ["PL4"] = "ArcLegacy|GameRes.Formats.Pearl.Pl4Format",
        ["GRP/RG"] = "ArcLegacy|GameRes.Formats.Bom.GrpFormat",
        ["IMG"] = "ArcFormats|GameRes.Formats.ScrPlayer.ImgFormat",
        ["IMG2"] = "ArcFormats|GameRes.Formats.ScrPlayer.Img2Format",
        ["PSB"] = "ArcFormats|GameRes.Formats.Pvns.PsbFormat",
        ["ERP"] = "ArcLegacy|GameRes.Formats.BRoom.ErpFormat",
        ["MI4"] = "ArcFormats|GameRes.Formats.ShiinaRio.Mi4Format",
        ["WBM"] = "ArcFormats|GameRes.Formats.WildBug.WbmFormat",
        ["GEC"] = "ArcFormats|GameRes.Formats.YellowPig.GecFormat",
        ["CompressedBG_MT"] = "ArcFormats|GameRes.Formats.HuneX.CompressedBGFormat",
        ["EPF"] = "ArcFormats|GameRes.Formats.Interheart.CandyFormat",
        ["GPH"] = "ArcFormats|GameRes.Formats.Elf.GphFormat",
        ["CZ"] = "ArcFormats|GameRes.Formats.Key.CzFormat",
        ["KG/ABOGADO"] = "ArcFormats|GameRes.Formats.Abogado.KgFormat",
        ["PIC/KAAS"] = "ArcFormats|GameRes.Formats.KAAS.PicFormat",
        ["GBC"] = "ArcFormats|GameRes.Formats.Primel.GbcFormat",
        ["GCC"] = "ArcFormats|GameRes.Formats.Elf.GccFormat",
        ["GYU"] = "ArcFormats|GameRes.Formats.ExHibit.GyuFormat",
        ["CG"] = "ArcFormats|GameRes.Formats.Ags.CgFormat",
        ["PX"] = "ArcFormats|GameRes.Formats.Leaf.PxFormat",
        ["LIM"] = "ArcFormats|GameRes.Formats.Liar.LimFormat",
        ["JBP"] = "ArcFormats|GameRes.Formats.Sviu.JbpFormat",
        ["GBP"] = "ArcFormats|GameRes.Formats.Sviu.GbpFormat",
        ["PB2"] = "ArcFormats|GameRes.Formats.Purple.Pb2Format",
        ["PB3"] = "ArcFormats|GameRes.Formats.Purple.Pb3Format",
        ["BIP/PS2"] = "ArcFormats|GameRes.Formats.Kid.BipFormat",
        ["BIP/PS2 compressed"] = "ArcFormats|GameRes.Formats.Kid.BipArkFormat",
        [ArtemisPngTag] = "ArcFormats|GameRes.Formats.Artemis.ImageNekoPNG",
        ["GGD"] = "ArcFormats|GameRes.Formats.Ikura.DrgIndexedFormat",
        ["GG2"] = "ArcFormats|GameRes.Formats.Ikura.Gga0Format",
        ["IPH"] = "ArcFormats|GameRes.Formats.TechnoBrain.IphFormat",
        ["TIM2"] = "ArcFormats|GameRes.Formats.DigitalWorks.Tim2Format",
        ["GXT"] = "ArcFormats|GameRes.Formats.Cri.GxtFormat",
        ["SBI"] = "ArcFormats|GameRes.Formats.Vitamin.SbiFormat",
        ["MFC"] = "ArcFormats|GameRes.Formats.Vitamin.MfcFormat",
        ["CRZ"] = "ArcFormats|GameRes.Formats.Crowd.CrzFormat",
        ["CPB/TYP1"] = "ArcFormats|GameRes.Formats.AZSys.Typ1Format",
        ["CPB"] = "ArcFormats|GameRes.Formats.AZSys.CpbFormat",
    };

    internal static IEnumerable<KeyValuePair<string, string>> Readers => Owners;
    internal static string Tag(string key) => key switch { CsWareGdtKey=>"GDT", "Saiki.BMX"=>"BMX", "Silky.MFG"=>"MFG", "Uran.NclImage"=>"NCL/URAN", "RAD/RINA"=>"RAD", "MGX/IMAGE"=>"MGX", "GPC/UCOM"=>"GPC", ArtemisPngTag=>"PNG", _=>key };
    internal static string? Owner(string tag) => Owners.GetValueOrDefault(tag);
    private static int I(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadInt32LittleEndian(b[at..]);
    private static int U(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt16LittleEndian(b[at..]);
    private static void Need(bool condition)
    {
        if (!condition) throw new InvalidDataException("专用图像头、像素长度或压缩数据无效");
    }

    internal static string? Candidate(ReadOnlySpan<byte> b, string ext, long size)
    {
        if (size<=MaxBytes)
        {
            if (IsGpx(b,ext,size)) return "GPX";
            if (IsEpegImage(b,size)) return "EPEG";
            if (ext==".sgf" && SolfaSgfHeader(b,size)) return "SGF/SOLFA";
            if (ext==".pac" && PlanTechPacHeader(b,size)) return "PAC/PLANTECH/IMAGE";
        }
        if (b.Length>=10 && size<=MaxBytes && ReaderForStudioRaster(b,ext,size) is {} studio)return studio;
        if (size<=MaxBytes && RawWrapperCandidate(b,ext,size) is {} rawWrapper)return rawWrapper;
        if (ext==".piz" && b.Length>=6 && b[4]==0x78 && ((b[4]*256+b[5])%31)==0)return "PIZ";
        if (b.StartsWith("TLG5.0\0raw\x1a"u8) || b.StartsWith("TLG0.0\0sds\x1a"u8))return "TLG";
        if (size <= MaxBytes && QuickDrawAndEngineCandidate(b, ext, size) is {} bitmap) return bitmap;
        if (EmoteDrefCandidate(b, ext, size)) return "DREF";
        if (size <= MaxBytes && RugpRipHeader(b, size, out _, out _)) return "RIP";
        if (b.Length < 14 || size > MaxBytes) return null;
        if (TextureContainerCandidate(b,ext) is {} textureContainer) return textureContainer;
        if (CommandRasterCandidate(b, size) is {} commandRaster) return commandRaster;
        if (MinkHyperWorksCandidate(b, ext, size) is {} hyperWorksRaster) return hyperWorksRaster;
        if (StudioEngineRasterCandidate(b, size) is {} studioEngineRaster) return studioEngineRaster;
        if (LegacyCompressedPictureCandidate(b, ext, size) is {} compressedPicture) return compressedPicture;
        if (ElfKeyPredictiveCandidate(b, ext, size) is {} elfKeyPredictive) return elfKeyPredictive;
        if (ElfLeafEngineCandidate(b, ext, size) is {} elfLeafRaster) return elfLeafRaster;
        if (PurpleAndSviuCandidate(b, size) is {} purplePhoto) return purplePhoto;
        if (DescriptorRasterCandidate(b, ext, size) is {} descriptorRaster) return descriptorRaster;
        if (RasterCodecCandidate(b, ext, size) is {} rasterCodec) return rasterCodec;
        if (PositionedRasterCandidate(b) is {} positioned) return positioned;
        if (PackedRasterCandidate(b) is {} packedRaster) return packedRaster;
        if (PonytailNmiCandidate(b) is {} nmi) return nmi;
        if (UgosCandidate(b,ext,size) is {} ugos) return ugos;
        if (IsCsWareGdt(b)) return CsWareGdtKey;
        if (MaplMiamiCandidate(b,ext) is {} maplMiami) return maplMiami;
        if (IzumiCandidate(b) is {} izumi) return izumi;
        if (NekotaroCandidate(b,ext) is {} nekotaro) return nekotaro;
        if (PlanarPaletteCandidate(b,ext,size) is {} planarPalette) return planarPalette;
        if (LiveMakerImageCandidate(b) is {} gale) return gale;
        if (MaiRasterCandidate(b, ext, size) is {} mai) return mai;
        if(b.StartsWith("SPDC"u8) || b.StartsWith("SPD8"u8) || b.StartsWith("SPD7"u8))return "SPD";
        if(b.StartsWith("DGC\0"u8))return "DGC";
        if(size>0x7c && b.StartsWith("dif\0"u8))return "DIF/MnV";
        if(I(b,0)==0x4d428e8c)return "GSA";
        if(ext!=".asd" && b.StartsWith("ktool210"u8))return "CGD/KTOOL";
        if(b.StartsWith("-BPA-"u8))return "BPA";
        if(b.StartsWith("MCG "u8))return "MCG";
        if(b.Length>=48 && I(b,0) is 0x014d50 or 0x024d50)return "PMS";
        if(AdvizRasterCandidate(b,ext,size) is {} adviz)return adviz;
        if(AyPioCandidate(b,ext,size) is {} pdt)return pdt;
        if(b.StartsWith("MAKI02  "u8))return "MAG/MAKI02";
        if(CaramelFcbHeader(b,size))return "FCB";
        if(PredictiveRasterCandidate(b,ext,size) is {} predictive)return predictive;
        if(b.StartsWith("_BMD"u8))return "BMD";
        if(b.Length>=87 && I(b,0)==1 && b[16..].StartsWith("Actor98"u8))return "PIC/GROCER";
        if(AdvSysGwdHeader(b,size))return "GWD";
        if(b.StartsWith("PC98)GPCFILE   \0"u8))return "GPC/PC98";
        if(b.StartsWith("KGF\0"u8))return "KGF";
        if(b.Length>=26 && b.StartsWith("8BPS\0\x01"u8))return "PSD";
        if(b.StartsWith("DZI\r\n"u8)||ext==".dzi" && b.StartsWith("DZI\n"u8))return "DZI";
        if(b.Length>=48 && b.StartsWith("Divided Picture"u8) && I(b,16)==1)return "DPO";
        if(b.Length>=63 && b.StartsWith("AGd\0"u8))return "ACG";
        if(MarblePrsHeader(b,size))return "PRS";
        if(StudioPaletteCandidate(b,ext,size) is {} studioPalette)return studioPalette;
        if(ClassicContainerImage(b,ext,size) is {} classicContainer)return classicContainer;
        if(KidAndLegacyTextureCandidate(b,ext,size) is {} kidTexture)return kidTexture;
        if(ImagePlaneCandidate(b,ext) is {} container)return container;
        if(ConsoleAndVitaminCandidate(b,ext) is {} console)return console;
        if(ConsoleTextureCandidate(b,ext,size) is {} consoleTexture)return consoleTexture;
        if(b.StartsWith("WIPF"u8) && (U(b,4)==1 || ext is not (".wip" or ".wi0" or ".msk" or ".mos")))return "WIP";
        if(ext==".chr" && b.Length>=32 && I(b,0)==size && I(b,4)>32 && I(b,4)<=size)return "CHR";
        if(b.StartsWith("ABMP6\0"u8))return "B/ABMP6";
        if(b.StartsWith(MngImageFiles.MngSignature))return "MNG";
        if(b.StartsWith("IMGD"u8))return "IMGD/WAG";
        if(b.StartsWith("PKT10\0"u8) || b.StartsWith("PKT20\0"u8) || b.StartsWith("PKT99\0"u8))return "PKT/DM";
        if(b.StartsWith("CTFF"u8))return "CTF";
        if(b.StartsWith("PRT\0"u8) && U(b,4) is 101 or 102)return "PRT";
        if(ext==".cmp" && size>=138 && (long)U(b,0)*U(b,2) is >0 and <=MaxPixels)return "CMP/ARK";
        if(ext==".abm" && size>=70 && b.Length>=30 && b.StartsWith("BM"u8) &&
            (short)U(b,28) is -8 or 1 or 8 or 24 or 32)return "ABM";
        if(b.StartsWith("MICOMSK00"u8))return "MAL";
        if(b.StartsWith("2.0\0"u8))return "WM2";
        if(b.StartsWith("HOT\0"u8) && (b[7]&0x21)==0x21)return "HOT";
        if(b.StartsWith("ALPd\0"u8))return "ALP/MEGU";
        if(b.StartsWith("UNH0"u8) && I(b,4)==1)return "UNH";
        if(b.StartsWith("TPW\x01"u8))return "IBM/ICE";
        if(ext==".sfg" && U(b,0) is 1 or 4 && 8+(long)U(b,0)*U(b,2)*U(b,4)+(U(b,0)==1?1024:0)==size)
            return "SFG";
        if(ext==".thp" && size>772 && U(b,0)>0)return "THP";
        if(ext==".ima" && b.Length>=16 && I(b,0)==0 && I(b,4)>8)return "IMA";
        if(ext==".lpg" && I(b,0)==1 && I(b,4) is 24 or 32)return "LPG";
        if(ext==".lsg" && b.StartsWith("BM\0\0"u8) && I(b,8) is 8 or 24)return "LSG";
        if(ext==".ncl" && (UranBitmapAt(b,size)!=null || U(b,8) is >=5 and <=256 && 25+U(b,8)>b.Length &&
            (uint)I(b,0)>1 && I(b,0)<size))return "Uran.NclImage";
        if(ext==".spc" && (uint)I(b,0) is >32 and <=0x5000000)return "SPC/Xbox360";
        if (LooksLikeXtx(b,ext,size)) return "XTX";
        if (TextureCandidate(b,ext,size) is {} legacyTexture)return legacyTexture;
        if (ColorMapCandidate(b,ext,size) is {} colorMap)return colorMap;
        if(b.StartsWith("RIFF"u8) && b[8..].StartsWith("IPF fmt "u8))return "IPF";
        if(b.StartsWith("S25\0"u8))return "S25";
        if(ext==".tan" && size>=1041 && U(b,0) is >0 and <=32767)return "TAN";
        if(b.StartsWith("spiel100"u8) && I(b,8)==1)return "CGD/SPIEL";
        if (BitmapWrapperCandidate(b,ext,size) is {} wrapper)return wrapper;
        if (ClassicRasterCandidate(b,ext,size) is {} classic)return classic;
        if (Pc98Candidate(b,ext,size) is {} pc98)return pc98;
        if (EarlyStillCandidate(b,ext,size) is {} early)return early;
        if (LayeredStillCandidate(b,ext,size) is {} layered)return layered;
        if (IndexedStillCandidate(b,ext,size) is {} indexed)return indexed;
        if (b.StartsWith("BM"u8))
        {
            if (b.Length >= 54 && ext == ".kgr" && U(b, 28) is 16 or 24) return "KGR";
            if (b.Length >= 56 && U(b, 14) == 0 && I(b, 16) == 40) return "PTI";
            return null;
        }
        if (ext == ".img")
        {
            if (b[0] == 0xbd && b[1] == 0xb2) return "IMG/BMP";
            if (I(b, 0) == unchecked((int)0xb8b1af76)) return "IMG/PNG";
            int w = I(b, 0), h = I(b, 4);
            if (w > 0 && h > 0 && (long)w*h <= MaxPixels && size - 3L*w*h is 8 or 10) return "IMG/HF";
        }
        if (b.StartsWith("CMP_"u8)) return "GRD";
        if (b.StartsWith("CSF"u8)) return "CSF";
        if (b.StartsWith("MD"u8) && (ext == ".md" || (b[10] & 3) == 3 && b[11..].StartsWith("BM"u8))) return "MD";
        if (b[5..].StartsWith("BM"u8))
        {
            if (ext == ".pbm" && (b[4] & 7) == 7) return "PBM";
            if ((b[4] & 15) == 15) return "BMP/ADVG";
        }
        if (b.Length >= 17 && b.StartsWith("SZDD"u8) && (b[14] & 3) == 3)
        {
            if (b[15..].StartsWith("BM"u8)) return "BM_";
            if (b[15] == 0xbd && b[16] == 0xb2) return "ZBM";
        }
        if(ext==".tex" && b.StartsWith("SZDD"u8))return "TEX/SZDD";
        if (b.Length >= 17 && b[2..].StartsWith("ike"u8) && b[15..].StartsWith("BM"u8)) return "BMP/IKE";
        if (b.StartsWith("NNNN"u8)) return "BMP/NNNN";
        if (b.StartsWith("Virgin Snow Compressed Data 1.0"u8)) return "GRA/VS";
        if (ext == ".pmp" && (b[0] ^ 0x21) == 0x78) return "PMP";
        if (b.StartsWith("GRPH"u8)) return "KGP";
        if (b.StartsWith("CELL"u8) && I(b, 4) == 0x010100) return "NCL";
        if (b.StartsWith("CP"u8) && (b[2] & 0xc0) == 0xc0 && b[3..].StartsWith("BM"u8)) return "BMP/CP";
        if (b.StartsWith("SCPz"u8)) return "SCP";
        if (b.StartsWith("NY"u8) && b.Length >= 54 && b[26] == 13 && b[27] == 12) return "GTO";
        if (b.StartsWith("GGPFAIKE"u8)) return "GGP";
        if (ext == ".gga" && U(b, 0) < 0x8000 && U(b, 2) < 0x8000 && I(b, 8) > 0 && 3L*U(b, 4)*U(b, 6) == I(b, 8)) return "GGA";
        if (b.StartsWith("GRP\0"u8) && size - 12 == 4L*U(b, 8)*U(b, 10)) return "GRP";
        if (b.Length >= 16 && b.StartsWith("BGRA"u8) && I(b, 4) == 0x08080808 &&
            I(b, 8) > 0 && I(b, 12) > 0 && (long)I(b, 8)*I(b, 12) <= MaxPixels && size - 16 == 4L*I(b, 8)*I(b, 12)) return "BGRA";
        if (b.StartsWith("PIC\0"u8)) return "PIC/SPRITE";
        if (b[0] == 0 && b[1] == 0x93) return "JPX";
        if (b[0] == 0xbd && b[1] == 0x59) return "Saiki.BMX";
        if (I(b, 0) == 0x7cf3c28b) return "TIG";
        if (I(b, 0) == 0x15a44a01) return "TIC";
        if (b.StartsWith("GAM\0"u8)) return "GAM";
        if (b.StartsWith("PXEN"u8)) return "EXP/CLIO";
        if (b.StartsWith("lgf"u8) && b[3] is 9 or 24 or 32) return "LGF";
        return MoreCandidate(b,ext,size) ?? ((ext is "" or ".pic") && SoftpalPicHeader(b,size)?"PIC/SOFTPAL":null)
            ?? (EushullyGpHeader(b,ext,size)?"GP/EUSHULLY":null)
            ?? (MagesConsoleHeader(b,ext,size)?MagesConsoleTexture:null)
            ?? (ext==".grp" && BroccoliGrpStream(b)>=0?"GRP/BROCCOLI":null);
    }

    internal static (byte[] Body, string Ext) Restore(byte[] b, string tag, string extension, CancellationToken token)
    {
        switch (tag)
        {
            case "GPX": return ReadGpx(b, token);
            case "EPEG": return ReadEpegImage(b, token);
            case "SGF/SOLFA": return ReadSolfaSgf(b, token);
            case "PAC/PLANTECH/IMAGE": return ReadPlanTechPac(b, token);
            case "PIZ": return ReadPiz(b, token);
            case "RIP": return ReadRugpRip(b, token, out _, out _);
            case "BMP/FD": return ReadMinkFd(b, token);
            case "G": return ReadHyperWorksG(b, token, out _, out _);
            case "I24": return ReadHyperWorksI24(b, token);
            case "PIC/NP": return ReadPaprikaNp(b, token);
            case "ABC": return ReadSarangAbc(b, token);
            case "PICT/MAC": return ReadQuickDraw(b, token, out _, out _);
            case "BMP/FC": return ReadMinkFc(b, token);
            case "PL4": return ReadPearlPl4(b, token);
            case "GRP/RG": return ReadBomGrp(b, token);
            case "IMG": return ReadScrPlayerImage(b, false, token);
            case "IMG2": return ReadScrPlayerImage(b, true, token);
            case "PSB": return ReadPvnsPsb(b, token);
            case "ERP": return ReadBroomErp(b, token);
            case "MI4": return ReadShiinaMi4(b, token);
            case "WBM": return ReadWildWbm(b, token);
            case "GEC": return ReadYellowPigGec(b, token, out _, out _);
            case "CompressedBG_MT": return ReadHunexCbg(b, token);
            case "EPF": return ReadCandyEpf(b, token, out _, out _);
            case "GPH": return ReadElfGph(b, token, out _, out _);
            case "CZ": return ReadKeyCz(b, token, out _, out _);
            case "KG/ABOGADO": return ReadAbogadoKg(b, token);
            case "PIC/KAAS": return ReadKaasPic(b, token);
            case "GBC": return ReadPrimelGbc(b, token);
            case "GCC": return ReadElfGcc(b,token,out _,out _);
            case "GYU": return ReadExhibitGyu(b,token);
            case "CG": return ReadAgsCg(b,token,out _,out _);
            case "PX": return ReadLeafPx(b,extension,token);
            case "LIM": return ReadLiarLim(b,token);
            case "JBP": return ReadSviuJbp(b,token);
            case "GBP": return ReadSviuGbp(b,token);
            case "PB2": return ReadPurplePb2(b,token);
            case "PB3": return ReadPurplePb3(b,token);
            case "ISG": return ReadIsmIsg(b,token);
            case "AGF": return ReadEushullyAgf(b,extension,token);
            case "PT1": return ReadFfaPt1(b, token, out _, out _);
            case "ELG": return ReadLucifenElg(b, token, out _, out _);
            case "DRG": return ReadIkuraDrg(b, token);
            case "ED8": return ReadAdPackEd8(b, token);
            case "EDT": return ReadAdPackEdt(b, token);
            case "SPD":return ReadTopCatSpd(b,token);
            case "DGC":return ReadDacDgc(b,token);
            case "GSA":return ReadBishopGsa(b,token,out _,out _);
            case "CGD/KTOOL":return ReadKtoolCgd(b,token);
            case "BPA":return ReadLiddellBpa(b,token);
            case "MCG":return ReadFncMcg(b,token,out _,out _);
            case "PMS":return ReadAlicePms(b,token,out _,out _);
            case "PIC/SOFTPAL":return ReadSoftpalPic(b,token);
            case "GIZ":return ReadAdvizGiz(b,true,null,null,null,token,out _,out _);
            case "PDT/UK2":return ReadAyPioPdt(b,false,token,out _,out _);
            case "PDT/5":return ReadAyPioPdt(b,true,token,out _,out _);
            case "PDT/BMP":return ReadAyPioWrappedBitmap(b,token);
            case "MAG/MAKI02":return ReadMakiMag(b,token,out _,out _);
            case "FCB":return ReadCaramelFcb(b,token);
            case "CRX":return ReadCircusCrx(b,token,out _,out _);
            case "SGF":return ReadEternitySgf(b,token);
            case "GH":return ReadSuccubusGh(b,token);
            case "BSG":return ReadBishopBsg(b,token,out _,out _);
            case "GD/C4":return ReadC4OrXexGd(b,true,token);
            case "GD/XEX":return ReadC4OrXexGd(b,false,token);
            case "BMD":return ReadBlackRainbowBmd(b,token);
            case "PIC/GROCER":return ReadGrocerPic(b,token);
            case "GWD":return ReadAdvSysGwd(b,token);
            case "GPC/PC98":return ReadAdv98Gpc(b,token,out _,out _);
            case "KGF":return ReadCadathKgf(b,token);
            case "PSD":return ReadAdobeComposite(b,token);
            case "ACG":return ReadMasysAg(b,token);
            case "MAG":return ReadBananaMag(b,token,out _,out _);
            case "MCG/MEBIUS":return ReadMebiusMcg(b,token,out _,out _);
            case "GSS":return ReadStudioGss(b,token);
            case "CII":return ReadUncannyCii(b,token);
            case "CP2":return ReadAquariumCp2(b,token);
            case "SPL":return ReadZyxSpl(b,token);
            case "KGD":return ReadKgdChunks(b,token);
            case "PRS":return ReadMarblePrs(b,token);
            case "GRC":return ReadSjGrc(b,token);
            case "GRD/SJ":return ReadSjGrd(b,token);
            case "DAT/SPEED":return ReadSjDat(b,token);
            case "BPC":return ReadCsBpc(b,token);
            case "EGN":return ReadEgn(b,token);
            case "SWG":return ReadSwg(b,token);
            case "CGF/CADATH":return ReadCadathCgf(b,token);
            case "CWP":return ReadCrowdCwp(b,token);
            case "BIP":return ReadBip(b,token);
            case "BIP/PS2":case "BIP/PS2 compressed":case ArtemisPngTag:
            case "GGD":case "GG2":case "IPH":
                return ReadKidAndLegacyTexture(b,tag,token);
            case "TIM2":return ReadTim2(b,token);
            case "GXT":return ReadGxt(b,token);
            case "SBI":case "MFC":return ReadVitamin(b,tag,token);
            case "CRZ":return ReadCrowdCrz(b,token);
            case "SG":case "MOE":case "MOE/MMD":case "IAF":case "ZIT":case "CHR/TIGERMAN":
                return RestoreAdditionalRaster(b,tag,extension,token);
            case "XTX": return ReadXtx(b,token);
            case "MAL": return ReadValkyriaMal(b,token);
            case "WM2": return ReadWm2(b,token);
            case "HOT": return ReadHdlHot(b,token);
            case "SFG": return ReadAlphaSfg(b,token);
            case "THP": return ReadPrimeThp(b,token);
            case "TEX/SZDD": return ReadCompressedDds(b,token);
            case "ALP/MEGU": return ReadMeguAlp(b,token);
            case "UNH": return ReadHarvestUnh(b,token);
            case "LPG": return ReadKogadoLpg(b,token);
            case "LSG": return ReadKogadoLsg(b,null,"",token);
            case "Uran.NclImage": return ReadUranBitmap(b,token);
            case "IMA": return ReadHillIma(b,token);
            case "IBM/ICE": return ReadIceBitmap(b,token);
            case "SPC/Xbox360": return ReadCompressedXtx(b,token);
            case "MTG":case "GTX":case "TIM/SLG":case "SYG":case "BIZ/2":case "NGP":case "WBI":
            case "CLM":case "CBM":case "TB1":case "TIL":case "GRA":case "AMAP":case "GR":
                return ReadLegacyTexture(b,tag,token);
            case "HMP":case "PB00":case "DZP":case "RAD/RINA":case "BGD":case "YCG":case "KGD1":case "CHD":
            case "BET":case "BET/SZDD":case "PRS/YP":case "TRI":
                return ReadColorMap(b,tag,token);
            case "IPF": return ReadIpfPicture(b,token);
            case "S25": return ReadRioStill(b,token);
            case "TAN": return ReadTanStill(b,token);
            case "TLG": return ReadTlg(b,token);
            case "GR2/Pola": return ReadPola(b,token);
            case "MGD/NSystem": return ReadNSystemMgd(b, token);
            case "AGF/AOI": return ReadAoiAgf(b, token);
            case "ALB": return ReadSlgAlb(b, token);
            case "AKB": return ReadSilkyAkb(b, token, out _, out _);
            case "CM/MAI" or "AM/MAI" or "MSK/MAI": return ReadMaiRaster(b, tag, token);
            case "EXT" or "NMT" or "PXL" or "KBM": return ReadRawWrapper(b, tag, token);
            case "GP/EUSHULLY": return ReadEushullyGp(b, token);
            case "KTX" or "TIM" or "GIM" or "TIM2/PS2 compressed" or "KLZ/KID PS2 compressed TIM2" or
                "LBG/PS2-SPC" or "SPC/PS2" or MagesConsoleTexture:
                return ReadConsoleTexture(b, tag, token);
            case "RCT": return ReadMajiroRct(b, token);
            case "LAG": return ReadStrikesLag(b, token);
            case "K4": return ReadGsxK4(b, token);
            case "MI2": return ReadMaplMi2(b,token);
            case "MIA": return ReadMiamiMia(b,token);
            case "BMP/uGOS": return ReadUgosPicture(b,token);
            case CsWareGdtKey: return ReadCsWareGdt(b,token,out _,out _);
            case "MAI/IZUMI": return ReadIzumiMai2(b,token,out _,out _);
            case "MI3": return ReadIzumiMai3(b,token);
            case "NCG": return ReadNekotaroNcg(b,token,out _,out _);
            case "GCMP": return ReadNekotaroGcmp(b,token);
            case "TCZ" or "TSZ": return ReadPonytailNmi(b, tag, token, out _, out _);
            case "LFG": return ReadLeafLfg(b, token, out _, out _);
            case "GRD/TMR-HIRO": return ReadTmrGrd(b, token, out _, out _);
            case "TPGF": return ReadTypesTpg(b, token);
            case "GAL": return ReadLiveMakerGal(b, token);
            case "GAL/X200": return ReadLiveMakerGalX(b, token);
            case "GRP/BROCCOLI": return ReadBroccoliGrp(b, token);
            case "ATX": return ReadCatSystemAtlas(b, token);
            case "YDG": return ReadYuRisYdg(b, token);
            case "EPA": return ReadPajamasEpa(b, token, out _, out _);
            case "CLS": return ReadLambdaCls(b, token, out _, out _);
            case "CGD/SPIEL": return ReadSpielImage(b,token);
            case "DPNG":case "BMP/RLE":case "MG1":case "K2":case "UTAGE":case "IAR/IMAGE":
            case "MGR":case "JMG":case "XL24":case "CWL":
                return ReadBitmapWrapper(b,tag,extension,token);
            case "DES98":case "DPC":case "G/SYSTEM98":case "GRA/TIARE":case "UG":case "PR1":case "AN1":
                return ReadPc98Image(b,tag,token);
            case "S5I":case "BGI":case "B5":case "VRS/DO":case "GGS":case "YGP":case "HHP":
            case "DAR":case "GEM":case "BPE":case "LZS":case "YKG":
                return ReadEarlyStill(b,tag,token);
            case "GRX":case "MGX/IMAGE":case "SGX":case "GFB":case "GPC/UCOM":case "RSG":case "CGD":
            case "MGO":case "NGC":case "MRL":case "XMG":case "ARGB":
                return ReadLayeredStill(b,tag,token);
            case "IES":case "GRB":case "MTL":case "GR3":case "TGF":
            case "RC8":case "PMG":case "BCF":case "GCP":
                return ReadIndexedStill(b,tag,token);
            case "PRT": return ReadKidPrt(b,token);
            case "CMP/ARK": return ReadArkCmp(b,token);
            case "ABM": return ReadLilimAbm(b,token);
            case "MNG": return ReadFirstMngPicture(b,token);
            case "IMGD/WAG": return ReadImgd(b);
            case "PKT/DM": return ReadDigitalMonkeyPicture(b,token);
            case "CTF": return ReadCtf(b,token);
            case "WIP": return ReadWillPicture(b,token);
            case "CHR": return ReadGameSystemPicture(b,token);
            case "B/ABMP6": return ReadAbmp6(b);
            case "G24": return Ai5Raster(b,tag,extension,token);
            case "IMG/BMP": case "IMG/PNG":
                Need(b.Length >= 32);
                for (int i = 0; i < 32; i++) b[i] ^= 255;
                return (b, tag == "IMG/BMP" ? ".bmp" : ".png");
            case "BMP/ADVG": case "PBM": case "MD": case "CSF": case "GRD": case "BM_": case "ZBM":
                return (UnpackBitmap(b, tag, token), ".bmp");
            case "BMP/IKE": return (LegacyAudio.Ike(b, token), ".bmp");
            case "BMP/NNNN": return (LegacyCompression.Mokopro(b, token), ".bmp");
            case "BMP/CP": return (PackedBitmap(b, 2, true, token), ".bmp");
            case "GAM": return (PackedBitmap(b, 8, false, token), ".bmp");
            case "EXP/CLIO": return (ExpandClio(b, token), ".bmp");
            case "SCP": return (ExpandScoop(b, token), ".bmp");
            case "PMP":
                Xor(b, [0x21], token);
                return (LegacyCompression.Inflate(b, token), ".bmp");
            case "GRA/VS":
                Need(b.Length > 32);
                Xor(b.AsSpan(32), [0x5a, 0xa5], token);
                return (LegacyCompression.Inflate(b.AsSpan(32), token), ".bmp");
            case "KGP":
                Need(b.Length >= 28 && I(b, 16) >= 0);
                int start = checked(20 + (b[12] == 0 ? 0 : I(b, 16) / 16 * 24));
                Need(start < b.Length);
                Xor(b.AsSpan(start), [(byte)(b[4] ^ b[5])], token);
                return (b[start..], ".png");
            case "GGP":
                Need(b.Length >= 36);
                int offset = I(b, 20), length = I(b, 24);
                Need(offset >= 28 && length > 0 && offset <= b.Length - length);
                Span<byte> key = stackalloc byte[8];
                for (int i = 0; i < key.Length; i++) key[i] = (byte)(b[i] ^ b[12 + i]);
                Xor(b.AsSpan(offset, length), key, token);
                return (b.AsSpan(offset, length).ToArray(), ".png");
            case "NCL": return Ncl(b, token);
            case "GTO":
                for (int i = 0; i < b.Length; i++) b[i] = unchecked((byte)(b[i] - 12));
                return (b, ".bmp");
            case "PIC/SPRITE":
                b.AsSpan(0, 10).Clear();
                "BM"u8.CopyTo(b);
                BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(2), b.Length);
                return (b, ".bmp");
            case "PTI":
                byte[] bmp = [.. b.AsSpan(0, 14), .. b.AsSpan(16)];
                BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
                return (bmp, ".bmp");
            case "JPX": case "Saiki.BMX":
                UnrotateSaiki(b);
                return (b, tag == "JPX" ? ".jpg" : ".bmp");
            case "TIG": case "TIC":
                uint state = 0x7f7f7f7f;
                for (int i = 0; i < b.Length; i++)
                {
                    if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
                    state = unchecked(state * 0x343fd + 0x269ec3);
                    b[i] = unchecked((byte)(b[i] - (state >> 16)));
                }
                return (b, tag == "TIG" ? ".png" : ".jpg");
            case "GGA":
                int w = U(b, 4), h = U(b, 6);
                Need(w > 0 && h > 0 && (long)w*h <= MaxPixels);
                var pixels = LegacyCompression.Lzss(b.AsSpan(12), token, 3*w*h, budget: MaxBytes);
                return Raster(w, h, pixels, 3, false, false, token);
            case "IMG/HF": return Raster(I(b, 0), I(b, 4), b.AsSpan(8, checked(3*I(b, 0)*I(b, 4))), 3, true, false, token);
            case "GRP": return Raster(U(b, 8), U(b, 10), b.AsSpan(12), 4, true, true, token);
            case "BGRA": return Raster(I(b, 8), I(b, 12), b.AsSpan(16), 4, false, true, token);
            case "KGR":
                int width = I(b, 18), height = I(b, 22);
                return U(b, 28) == 24 ? Raster(width, height, b.AsSpan(54), 3, true, false, token) :
                    Rgb16(width, height, b.AsSpan(54), true, token);
            case "LGF":
                int lw = U(b, 4), lh = U(b, 6);
                return b[3] == 9 ? IndexedLeaf(lw, lh, b.AsSpan(12), token) :
                    Raster(lw, lh, b.AsSpan(12), b[3]/8, false, false, token);
            default: return RestoreAdditional(b,tag,token);
        }
    }

    private static (byte[] Body, string Ext) ReadPiz(byte[] data, CancellationToken token)
    {
        Need(data.Length > 4 && BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(0, 4)) == data.Length - 4);
        using var input = new MemoryStream(data, 4, data.Length - 4, writable: false);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int read = zlib.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            Need(output.Length + read <= MaxBytes);
            output.Write(buffer, 0, read);
        }
        byte[] bmp = output.ToArray();
        Need(bmp.Length >= 54 && bmp.AsSpan().StartsWith("BM"u8));
        return (bmp, ".bmp");
    }

    private static byte[] UnpackBitmap(byte[] b, string tag, CancellationToken token)
    {
        int start = tag switch { "BMP/ADVG" or "PBM" => 4, "MD" => 10, "CSF" => 11, "GRD" => 12, _ => 14 };
        bool szdd = tag is "BM_" or "ZBM";
        int? size = tag == "PBM" ? I(b, 0) : tag == "ZBM" ? I(b, 10) : null;
        var data = LegacyCompression.Lzss(b.AsSpan(start), token, size,
            fill: szdd || tag == "GRD" ? (byte)32 : (byte)0,
            ringStart: szdd ? 0xff0 : 0xfee, budget: MaxBytes);
        if (tag == "ZBM") Xor(data.AsSpan(0, Math.Min(100, data.Length)), [255], token);
        return data;
    }

    private static void Xor(Span<byte> data, ReadOnlySpan<byte> key, CancellationToken token)
    {
        for (int i = 0; i < data.Length; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            data[i] ^= key[i % key.Length];
        }
    }

    private static void UnrotateSaiki(byte[] data)
    {
        int decodedLength = Math.Min(202, data.Length);
        data[0] ^= 255;
        data[1] = Rotate((byte)~data[1], 1);
        int shift = 1, remaining = data[0];
        for (int i = 2; i < decodedLength; i++)
        {
            data[i] = Rotate(data[i], shift);
            if (++shift == 7) shift = 1;
            if (--remaining != 0) continue;
            remaining = shift <= 4 ? data[1] : data[0];
            shift = 1;
        }
        static byte Rotate(byte value, int n) => (byte)((value << n) | (value >> (8 - n)));
    }

    private static (byte[] Body, string Ext) Raster(int w, int h, ReadOnlySpan<byte> source, int stride, bool bottomUp, bool alpha, CancellationToken token,int pitch=0)
    {
        if(pitch==0) pitch=checked(w*stride);
        Need(w > 0 && h > 0 && (long)w*h <= MaxPixels && pitch>=w*stride && source.Length == (long)pitch*h);
        var bgra = new byte[4*w*h];
        for (int y = 0; y < h; y++)
        {
            token.ThrowIfCancellationRequested();
            int from = (bottomUp ? h - y - 1 : y)*pitch;
            for (int x = 0, dest = y*w*4; x < w; x++, from += stride, dest += 4)
            {
                bgra[dest] = source[from];
                bgra[dest + 1] = source[from + 1];
                bgra[dest + 2] = source[from + 2];
                bgra[dest + 3] = alpha ? source[from + 3] : (byte)255;
            }
        }
        return Encode(w, h, bgra, token);
    }

    private static (byte[] Body, string Ext) Rgb16(int w, int h, ReadOnlySpan<byte> source, bool bottomUp, CancellationToken token,bool use565=true,int pitch=0,ReadOnlySpan<byte> alpha=default)
    {
        if(pitch==0) pitch=checked(w*2);
        Need(w > 0 && h > 0 && (long)w*h <= MaxPixels && pitch>=w*2 && source.Length == (long)pitch*h);
        var bgra = new byte[4*w*h];
        for (int y = 0; y < h; y++)
        {
            token.ThrowIfCancellationRequested();
            int from = (bottomUp ? h - y - 1 : y)*pitch;
            for (int x = 0, dest = 4*y*w; x < w; x++, from += 2, dest += 4)
            {
                int v = U(source, from);
                bgra[dest] = Expand5(v & 31);
                int green = (v >> 5) & (use565 ? 63 : 31);
                bgra[dest + 1] = use565 ? (byte)((green << 2) | (green >> 4)) : Expand5(green);
                bgra[dest + 2] = Expand5((v >> (use565 ? 11 : 10)) & 31);
                bgra[dest + 3] = alpha.IsEmpty?(byte)255:alpha[dest/4];
            }
        }
        return Encode(w, h, bgra, token);
        static byte Expand5(int v) => (byte)((v << 3) | (v >> 2));
    }

    private static (byte[] Body, string Ext) IndexedLeaf(int w, int h, ReadOnlySpan<byte> source, CancellationToken token)
    {
        Need(w > 0 && h > 0 && (long)w*h <= MaxPixels && source.Length == 1024 + (long)w*h);
        var bgra = new byte[4*w*h];
        for (int i = 0; i < w*h; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            int palette = 4*source[1024 + i];
            bgra[4*i] = source[palette + 2];
            bgra[4*i + 1] = source[palette + 1];
            bgra[4*i + 2] = source[palette];
            bgra[4*i + 3] = 255;
        }
        return Encode(w, h, bgra, token);
    }

    private static (byte[] Body, string Ext) Encode(int w, int h, byte[] bgra, CancellationToken token) =>
        (PgdPng.Encode(new() { Width = w, Height = h, Bgra = bgra }, token), ".png");

    private static (byte[] Body, string Ext) Ncl(byte[] source, CancellationToken token)
    {
        Need(source.Length >= 90 && source.AsSpan(36).StartsWith("BM"u8));
        int w = I(source, 24), h = I(source, 28), length = I(source, 38);
        Need(length >= 54 && length <= source.Length - 36 && w > 0 && h > 0 && (long)w*h <= MaxPixels);
        byte[] bitmap = source.AsSpan(36, length).ToArray();
        Need(I(bitmap, 18) == w && Math.Abs((long)I(bitmap, 22)) == h);
        int alphaAt = 36 + length;
        if (alphaAt == source.Length) return (bitmap, ".bmp");
        Need(source.Length - alphaAt >= 54 && source.AsSpan(alphaAt).StartsWith("BM"u8));
        byte[] mask = source[alphaAt..];
        Need(I(mask, 2) == mask.Length && I(mask, 18) == w && Math.Abs((long)I(mask, 22)) == h);
        byte[] rgba = HgJpeg.Decode(bitmap, w, h), alphaPixels = HgJpeg.Decode(mask, w, h);
        for (int i = 0; i < rgba.Length; i += 4)
        {
            Need(alphaPixels[i] == alphaPixels[i + 1] && alphaPixels[i] == alphaPixels[i + 2]);
            rgba[i + 3] = alphaPixels[i];
        }
        return Encode(w, h, rgba, token);
    }

    private static byte[] PackedBitmap(byte[] data, int pos, bool bellDa, CancellationToken token)
    {
        byte[] ring = new byte[bellDa ? 4096 : 256];
        int mask = ring.Length - 1;
        int at = bellDa ? 1 : 0;
        using var output = new MemoryStream();
        while (pos < data.Length)
        {
            token.ThrowIfCancellationRequested();
            int bits = Read();
            if (!bellDa) bits |= Read() << 8;
            int flags = bellDa ? 8 : 16;
            for (int i = 0; i < flags && pos < data.Length; i++)
            {
                bool literal = bellDa ? (bits & (128 >> i)) != 0 : (bits & (1 << i)) == 0;
                if (literal)
                {
                    Emit((byte)Read());
                    continue;
                }
                int first = Read(), second = Read();
                int from = bellDa ? (first << 4) | (second >> 4) : at - first;
                int count = bellDa ? 2 + (second & 15) : second;
                for (int j = 0; j < count; j++) Emit(ring[(from + j) & mask]);
            }
        }
        return output.ToArray();

        int Read()
        {
            Need(pos < data.Length);
            return data[pos++];
        }
        void Emit(byte b)
        {
            Need(output.Length < MaxBytes);
            ring[at++ & mask] = b;
            output.WriteByte(b);
        }
    }

    private static byte[] ExpandScoop(byte[] data, CancellationToken token)
    {
        int length = I(data, 4) ^ 0x65641538;
        Need(length >= 54 && length <= MaxBytes);
        byte[] result = new byte[length];
        int pos = 8, at = 0;
        uint flags = 0;
        int value = 0x7f, before = 0;
        while (at < length)
        {
            if ((at & 0xffff) == 0) token.ThrowIfCancellationRequested();
            bool match = (flags & 0x80000000) != 0;
            flags <<= 1;
            if (flags == 0)
            {
                Need(pos <= data.Length - 4);
                flags = (uint)I(data, pos);
                Need(flags != 0);
                pos += 4;
                continue;
            }
            if (!match)
            {
                before = value;
                value ^= Read();
                result[at++] = (byte)value;
                continue;
            }
            Need(pos <= data.Length - 2);
            int word = (U(data, pos) + (int)(flags & 0xffff)) & 0xffff;
            pos += 2;
            int count = word >> 12;
            if (count == 0)
            {
                count = (before + Read()) & 255;
                Need(count > 0);
                count += 15;
            }
            int from = at - 1 - (word & 0xfff);
            Need(from >= 0);
            count = Math.Min(count + 2, length - at);
            for (int j = 0; j < count; j++) result[at++] = result[from++];
        }
        return result;
        int Read()
        {
            Need(pos < data.Length);
            return data[pos++];
        }
    }

    private static byte[] ExpandClio(byte[] data, CancellationToken token)
    {
        Need(data.Length > 40);
        int length = I(data, 36);
        Need(length is >= 54 and <= MaxBytes);
        byte[] result = new byte[length];
        byte[] left = new byte[256], right = new byte[256];
        byte[] stack = new byte[32];
        int pos = 40, at = 0;
        while (at < length)
        {
            token.ThrowIfCancellationRequested();
            for (int i = 0; i < left.Length; i++) left[i] = (byte)i;
            int index = 0;
            while (index < 256)
            {
                int control = Read();
                if (control > 127)
                {
                    index += control - 127;
                    Need(index <= 256);
                    control = 0;
                }
                if (index == 256) break;
                Need(index + control < 256);
                for (int n = 0; n <= control; n++, index++)
                {
                    left[index] = Read();
                    if (left[index] != index) right[index] = Read();
                }
            }
            int count = Read() << 8 | Read();
            Need(count > 0);
            int depth = 0;
            while (depth > 0 || count > 0)
            {
                byte symbol = depth > 0 ? stack[--depth] : ReadLiteral();
                if (left[symbol] != symbol)
                {
                    Need(depth <= stack.Length - 2);
                    stack[depth++] = right[symbol];
                    stack[depth++] = left[symbol];
                    continue;
                }
                Need(at < length);
                result[at++] = symbol;
            }
            byte ReadLiteral()
            {
                count--;
                return Read();
            }
        }
        return result;
        byte Read()
        {
            Need(pos < data.Length);
            return data[pos++];
        }
    }

    private static (byte[] Body, string Ext) ReadTlg(byte[] data, CancellationToken token)
    {
        var image = TlgImage.Decode(data, token);
        return (PgdPng.Encode(image, token), ".png");
    }
}
