using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

/// <summary>Independent directory implementations for legacy containers which do not share an engine.</summary>
internal static partial class LegacyArchives
{
    private sealed record Registration(string Key,string Owner,byte[] Signature,string Extension,string? Name=null);
    private static readonly Registration[] Formats=[
        new("FLAT","ArcFormats|GameRes.Formats.AliceSoft.FlatOpener",[],".flat"),
        new("HIP/ARC","ArcFormats|GameRes.Formats.Elf.HipArchiveOpener","hip\0"u8.ToArray(),".hip"),
        new("FAR/DC","ArcFormats|GameRes.Formats.Minori.FarOpener","FaV2"u8.ToArray(),".far"),
        new("NEKO/SPR","ArcFormats|GameRes.Formats.NekoNyan.SpriteArcDAT",[],".dat"),
        new("DPNG/ARC","ArcFormats|GameRes.Formats.Qlie.DpngArchiveOpener","DPNG"u8.ToArray(),".dpng"),
        new("SEC4","ArcFormats|GameRes.Formats.Solfa.Sec4Opener","SEC4"u8.ToArray(),".sec4"),
        new("SGF/SAS","ArcFormats|GameRes.Formats.Solfa.SgfOpener","SGF0"u8.ToArray(),".sgf"),
        new("ARC/ZENOS","ArcFormats|GameRes.Formats.Rpm.ZenosOpener",[],".arc"),
        new("ARCH","ArcFormats|GameRes.Formats.ZeroNovel.ArchFormat","ARCH"u8.ToArray(),".arch"),
        new("RBPACK","ArcFormats|GameRes.Formats.RbPack.RbPackOpener","BKNPAK"u8.ToArray(),""),
        new("SGBPACK","ArcFormats|GameRes.Formats.SgbPack.SgbPackOpener","SGBDAT"u8.ToArray(),""),
        new("TAD","ArcFormats|GameRes.Formats.Tad.TadOpener",[],".tad"),
        new("ACV","ArcFormats|GameRes.Formats.NonColor.AcvOpener",Convert.FromHexString("41435631"),".dat"),
        new("ARD/ADVRUN","ArcFormats|GameRes.Formats.AdvRun.ArdOpener",[],".ard"),
        new("ARC/noncolor","ArcFormats|GameRes.Formats.NonColor.DatOpener",[],".dat"),
        new("DAT/MINATO","ArcFormats|GameRes.Formats.Minato.MinatoDatOpener",[],".dat"),
        new("ARC/AZ","ArcFormats|GameRes.Formats.AZSys.ArcOpener","ARC\x1a"u8.ToArray(),".arc"),
        new("ARC/AZ/encrypted","ArcFormats|GameRes.Formats.AZSys.ArcEncryptedOpener",[],".arc"),
        new("ARC/AZ/ISAAC","ArcFormats|GameRes.Formats.AZSys.ArcIsaacEncryptedOpener",[],".arc"),
        new("DATA/Csystem","ArcFormats|GameRes.Formats.Cyberworks.DataOpener",[],".data"),
        new("ARC/Cyberworks/2","ArcFormats|GameRes.Formats.Cyberworks.DatOpener2024",[],".dat|.04|.05|.06|.app"),
        new("CSAF","ArcFormats|GameRes.Formats.FamilyAdvSystem.CsafOpener","CSAF"u8.ToArray(),""),
        new("WAR/1.0","ArcFormats|GameRes.Formats.Forest.War0Opener","WARC 1.0"u8.ToArray(),".war"),
        new("WAR","ArcFormats|GameRes.Formats.ShiinaRio.WarOpener","WARC 1.1"u8.ToArray(),".war"),
        new("DAT/GX4LIB","ArcFormats|GameRes.Formats.Unity.Gx4Lib.DatOpener",[],".dat"),
        new("GRP/ICE","ArcFormats|GameRes.Formats.Ankh.GrpOpener",[],".grp|.bin|.dat|.vc"),
        new("IKURA/GDL","ArcFormats|GameRes.Formats.Ikura.MpxOpener","SM2MPX10"u8.ToArray(),""),
        new("IDA","ArcLegacy|GameRes.Formats.Inspire.IdaOpener","XAF\0"u8.ToArray(),".ida|.mha"),
        new("SERAPH/ARCH","ArcFormats|GameRes.Formats.Seraphim.ArchPacOpener",[],".dat","ArchPac.dat"),
        new("MCDAT/LightVN","ArcFormats|GameRes.Formats.LightVN.McdatOpener",[],".mcdat","0.mcdat"),
        new("PAK/HyPack","ArcFormats|GameRes.Formats.Hypatia.PakOpener","HyPack"u8.ToArray(),".pak|.dat"),
        new("EVB","ArcFormats|GameRes.Formats.Enigma.EvbPackOpener",[],".exe"),
        new("DXR","ArcFormats|GameRes.Formats.Macromedia.DxrOpener",[],".dxr|.cxt|.cct|.dcr|.dir|.exe"),
        new("SWF","ArcFormats|GameRes.Formats.Macromedia.SwfOpener",[],".swf"),
        new("ARC/Cyberworks","ArcFormats|GameRes.Formats.Cyberworks.DatOpener",[],".dat|.04|.05|.06|.app"),
        new("ARC/Csystem","ArcFormats|GameRes.Formats.Cyberworks.OldDatOpener",[],".dat"),
        new("ARC/Csystem/2","ArcFormats|GameRes.Formats.Cyberworks.OldDatOpener2",[],".dat"),
        new("SMV","ArcFormats|GameRes.Formats.Will.SmvOpener",Convert.FromHexString("534D5631"),""),
        new("MBM","ArcLegacy|GameRes.Formats.Logg.MbmOpener",[],".mbm"),
        new("PACK/BONK","ArcFormats|GameRes.Formats.Bonk.PackOpener",[],".pack"),
        new("DAT/PMASTER","ArcFormats|GameRes.Formats.Unity.PMaster.DatOpener",[],".dat"),
        new("PACK/AIMS","ArcFormats|GameRes.Formats.Aims.PackOpener",Convert.FromHexString("5041434B"),""),
        new("DAT/GM","ArcLegacy|GameRes.Formats.Eve.GmDatOpener",Convert.FromHexString("474D312E30"),""),
        new("APP/Csystem","ArcFormats|GameRes.Formats.Cyberworks.AppOpener",[],".appendix"),
        new("CRM","ArcFormats|GameRes.Formats.Circus.CrmOpener",Convert.FromHexString("43525842"),""),
        new("KPC","ArcFormats|GameRes.Formats.KScript.KpcOpener",Convert.FromHexString("5343525041434B31"),""),
        new("DAT/yanepack","ArcFormats|GameRes.Formats.Parsley.CgOpener",Convert.FromHexString("79616E657061636B"),""),
        new("ARC/SILKY'S","ArcFormats|GameRes.Formats.Silky.ArcOpener",[],".arc"),
        new("DAT/VALKYRIA","ArcFormats|GameRes.Formats.Valkyria.DatOpener",[],".dat"),
        new("DAT/ANKH","ArcFormats|GameRes.Formats.Ankh.DatOpener",[],".dat"),
        new("PCK/CIRCUS","ArcFormats|GameRes.Formats.Circus.PckOpener",[],".pck|.dat"),
        new("PAK/cromwell","ArcFormats|GameRes.Formats.Cromwell.GraphicPakOpener",Convert.FromHexString("47726170686963205061636B44617461"),""),
        new("SDA/MMFASS","ArcLegacy|GameRes.Formats.Mmfass.SdaOpener",Convert.FromHexString("5341"),""),
        new("DAT/MIK01","ArcFormats|GameRes.Formats.Maika.MikOpener",Convert.FromHexString("4D494B30311A00"),""),
        new("BIN/ABEL","ArcFormats|GameRes.Formats.Abel.FilepakOpener",[],".bin"),
        new("DAT/ACHV","ArcFormats|GameRes.Formats.Antique.PakOpener",Convert.FromHexString("41434856"),""),
        new("CFP/CAPYBARA","ArcFormats|GameRes.Formats.Winters.CfpOpener",Convert.FromHexString("43415059424152412044415420303032"),""),
        new("DAT/CAPYBARA","ArcFormats|GameRes.Formats.Winters.DatOpener",Convert.FromHexString("43415059424152412044415420303031"),""),
        new("BSA","ArcFormats|GameRes.Formats.Bishop.BsaOpener",Convert.FromHexString("425341726300"),""),
        new("AQA","ArcLegacy|GameRes.Formats.Unknown.AqaOpener",Convert.FromHexString("41514120"),""),
        new("MAI","ArcFormats|GameRes.Formats.MAI.ArcOpener",Convert.FromHexString("4D41490A"),""),
        new("ARC/ONE-UP","ArcFormats|GameRes.Formats.OneUp.ArcOpener",Convert.FromHexString("00415243"),""),
        new("PACK2/Palette","ArcFormats|GameRes.Formats.Palette.Pak2Opener",Convert.FromHexString("055041434B32"),""),
        new("MGD","ArcFormats|GameRes.Formats.Megu.MgdOpener",Convert.FromHexString("4D4744"),""),
        new("CCF","ArcFormats|GameRes.Formats.BlackRainbow.CcfOpener",Convert.FromHexString("43436622"),""),
        new("DAT/EGO/0","ArcFormats|GameRes.Formats.Ego.OldDatOpener",[],".dat"),
        new("PCK","ArcFormats|GameRes.Formats.Crowd.PckOpener",[],".pck"),
        new("ARC/KISS","ArcFormats|GameRes.Formats.Kiss.ArcOpener",[],".arc"),
        new("OPK","ArcFormats|GameRes.Formats.Cromwell.OpkOpener",Convert.FromHexString("566F6963654F67675061636B46696C65"),""),
        new("PMA","ArcFormats|GameRes.Formats.ScenePlayer.PmaOpener",[],".pma"),
        new("DAT/NNNN","ArcFormats|GameRes.Formats.Mokopro.NNNNOpener",Convert.FromHexString("4E4E4E4E"),".dat"),
        new("PB","ArcFormats|GameRes.Formats.KAAS.PbOpener",[],".pb"),
        new("RAD","ArcLegacy|GameRes.Formats.RSystem.RadOpener",[],".rad"),
        new("ARY","ArcLegacy|GameRes.Formats.Pearl.AryOpener",[],".ary"),
        new("NSC","ArcLegacy|GameRes.Formats.Nekotaro.NscOpener",Convert.FromHexString("4E534346"),""),
        new("TCD","ArcFormats|GameRes.Formats.TopCat.TcdOpener",[], ""),
        new("ARC/Tactics","ArcFormats|GameRes.Formats.Tactics.ArcOpener","TACTICS_ARC_FILE"u8.ToArray(),".arc|.adf"),
        new("ARC/Tactics/2","ArcFormats|GameRes.Formats.Tactics.Arc2Opener","TACTICS_ARC_FILE"u8.ToArray(),".arc"),
        new("IAR","ArcFormats|GameRes.Formats.Sas5.IarOpener","iar "u8.ToArray(),""),
        new("SEC5","ArcFormats|GameRes.Formats.Sas5.Sec5Opener","SEC5"u8.ToArray(),""),
        new("DAT/MK2","ArcFormats|GameRes.Formats.Maika.Mk2Opener",[], ""),
        new("PCK/AVG","ArcFormats|GameRes.Formats.Strikes.PckOpener",[],".pck","AVGDatas.pck"),
        new("DPK","ArcFormats|GameRes.Formats.Dac.DpkOpener","DPK\0"u8.ToArray(),""),
        new("MBL","ArcFormats|GameRes.Formats.Marble.MblOpener",[],".mbl|.dns"),
        new("MMA","ArcFormats|GameRes.Formats.Mnp.MmaOpener","ARC!"u8.ToArray(),""),
        new("A5R","ArcLegacy|GameRes.Formats.Pinky.A5rOpener","PCRS"u8.ToArray(),".a5r|.a5e"),
        new("PAK/G2","ArcFormats|GameRes.Formats.G2.PakOpener","GCEX"u8.ToArray(),""),
        new("VAFS","ArcFormats|GameRes.Formats.Softpal.VafsOpener","VAFSH"u8.ToArray(),""),
        new("BIN/PAC","ArcFormats|GameRes.Formats.DigitalWorks.BinOpener",[],".bin|.pac"),
        new("MRG/FC01","ArcFormats|GameRes.Formats.FC01.MrgOpener",[0x4D,0x52,0x47,0x00],""),
        new("MRG/2","ArcFormats|GameRes.Formats.FC01.Mrg2Opener",[0x4D,0x52,0x47,0x00],""),
        new("MCA","ArcFormats|GameRes.Formats.FC01.McaOpener",[0x4D,0x43,0x41,0x20],""),
        new("BDF","ArcFormats|GameRes.Formats.Zyx.BdfOpener",[],".bdf"),
        new("GAN","ArcFormats|GameRes.Formats.Ikura.GanOpener",[0x47,0x41,0x4E,0x4D,0x30,0x31,0x30,0x30],""),
        new("PBZ","ArcFormats|GameRes.Formats.Pvns.PbzOpener",[0x50,0x42,0x5A,0x31],""),
        new("LST","ArcFormats|GameRes.Formats.Nexton.LstOpener",[],""),
        new("FLT","ArcFormats|GameRes.Formats.FrontWing.FltOpener",[0x4C,0x49,0x42,0x5F],""),
        new("DAT/Ail","ArcFormats|GameRes.Formats.Ail.DatOpener",[],".dat|.snl"),
        new("SAF","ArcFormats|GameRes.Formats.Rits.SafOpener",[],".saf"),
        new("CAF","ArcFormats|GameRes.Formats.Tail.CafOpener",[0x43,0x41,0x46,0x30],""),
        new("ARC3","ArcFormats|GameRes.Formats.CaramelBox.Arc3Opener",[0x61,0x72,0x63,0x33],""),
        new("ARC4","ArcFormats|GameRes.Formats.CaramelBox.Arc4Opener",[0x41,0x52,0x43,0x34],""),
        new("ARC/KOGADO","ArcFormats|GameRes.Formats.Kogado.ArcOpener",[0xBE,0xAD,0xBC,0xA8],""),
        new("ALL/GIGA","ArcLegacy|GameRes.Formats.Giga.AllOpener",[],".273"),
        new("LPK","ArcFormats|GameRes.Formats.Lucifen.LpkOpener","LPK1"u8.ToArray(),".lpk"),
        new("LPK/KOGADO","ArcFormats|GameRes.Formats.Kogado.LpkOpener",[],".lpk"),
        new("XPK","ArcFormats|GameRes.Formats.KiriKiri.XpkOpener",Convert.FromHexString("58504B311A"),""),
        new("LWG","ArcFormats|GameRes.Formats.Liar.LwgOpener",Convert.FromHexString("4C470100"),""),
        new("PAK/KEY","ArcFormats|GameRes.Formats.Key.PakOpener",[],".pak"),
        new("VPK1","ArcFormats|GameRes.Formats.Will.VpkOpener",Convert.FromHexString("56504B31"),""),
        new("WSM4","ArcFormats|GameRes.Formats.Will.Wsm4Opener",Convert.FromHexString("57534D34"),""),
        new("MC/SERAPH","ArcFormats|GameRes.Formats.Seraphim.McOpener",Convert.FromHexString("000000004D43"),""),
        new("DAT/SCN","ArcFormats|GameRes.Formats.Parsley.ScnDatOpener",[],".dat","scn.dat"),
        new("ARC/AZURITE","ArcFormats|GameRes.Formats.Silky.SilkyArcOpener",[],".arc"),
        new("MNV","ArcFormats|GameRes.Formats.MnoViolet.DatOpener",[],".mnv"),
        new("LIB","ArcFormats|GameRes.Formats.Malie.LibOpener",Convert.FromHexString("4C494200"),""),
        new("PP/ILLUSION","ArcFormats|GameRes.Formats.Illusion.PpOpener","[PPVER]\0"u8.ToArray(),".pp"),
        new("LIBP","ArcFormats|GameRes.Formats.Malie.DatOpener",[],".dat|.lib"),
        new("LIBU","ArcFormats|GameRes.Formats.Malie.LibUOpener",Convert.FromHexString("4C494255"),""),
        new("IFX","ArcFormats|GameRes.Formats.Winters.IfxOpener",Convert.FromHexString("65000000"),".ifx"),
        new("DAF1","ArcFormats|GameRes.Formats.DenSdk.Daf1Opener",Convert.FromHexString("44414631"),""),
        new("DAF2","ArcFormats|GameRes.Formats.DenSdk.Daf2Opener",Convert.FromHexString("44414632"),""),
        new("FFA/JDAT","ArcFormats|GameRes.Formats.Ffa.JDatOpener",[],".dat"),
        new("FFA/ARC","ArcFormats|GameRes.Formats.Ffa.ArcOpener",Convert.FromHexString("4D3254"),""),
        new("DRS","ArcFormats|GameRes.Formats.Ikura.DrsOpener",[],".drs"),
        new("PX/IVORY","ArcFormats|GameRes.Formats.Ivory.PxOpener",Convert.FromHexString("66505820"),""),
        new("PAK/ScrPlayer","ArcFormats|GameRes.Formats.ScrPlayer.PakOpener",Convert.FromHexString("706163"),""),
        new("SPD/SLG","ArcFormats|GameRes.Formats.Slg.SpdOpener",Convert.FromHexString("53465000"),".spd"),
        new("PKG/ARCHIVE","ArcFormats|GameRes.Formats.Tail.PkgOpener",Convert.FromHexString("504B4720"),""),
        new("SUD","ArcFormats|GameRes.Formats.Triangle.SudOpener",[],".sud"),
        new("IFP","ArcFormats|GameRes.Formats.Winters.IfpOpener",Convert.FromHexString("494147535F4946505F303120"),""),
        new("BIN/Xuse","ArcFormats|GameRes.Formats.Xuse.BinOpener",Convert.FromHexString("01000000"),".bin"),
        new("GD/Xuse","ArcFormats|GameRes.Formats.Xuse.GdOpener",[],".gd"),
        new("XARC/XUSE","ArcFormats|GameRes.Formats.Xuse.XarcOpener",Convert.FromHexString("58415243"),""),
        new("VOL/ELF","ArcFormats|GameRes.Formats.Elf.VolOpener",[],".vol"),
        new("ARC/ADVSYS3","ArcFormats|GameRes.Formats.AdvSys.ArcOpener",[],".dat"),
        new("DAT/BLD","ArcFormats|GameRes.Formats.BellDa.BldOpener",Convert.FromHexString("424C4430"),""),
        new("DAT/BR","ArcFormats|GameRes.Formats.BlackRainbow.DatOpener",[],".dat"),
        new("PAC/VC","ArcFormats|GameRes.Formats.Circus.VcPacOpener",Convert.FromHexString("01000000"),".pac"),
        new("DAT/TRIANGLE","ArcFormats|GameRes.Formats.Triangle.DatOpener",[],".dat"),
        new("FL2/AARU","ArcLegacy|GameRes.Formats.Aaru.Fl2Opener",Convert.FromHexString("464C322E30"),""),
        new("FL3/AARU","ArcLegacy|GameRes.Formats.Aaru.Fl3Opener",Convert.FromHexString("464C332E30"),""),
        new("X/AKATOMBO","ArcLegacy|GameRes.Formats.Akatombo.XOpener",[],".x"),
        new("DAT/PACK","ArcLegacy|GameRes.Formats.Aos.DatOpener",[],".dat"),
        new("PEL","ArcLegacy|GameRes.Formats.Dall.PelOpener",[],".pel"),
        new("PAQ/FORCE","ArcLegacy|GameRes.Formats.Force.PaqOpener",[],".paq"),
        new("DAT/PAC","ArcLegacy|GameRes.Formats.KeroQ.PacOpener",Convert.FromHexString("89504143"),".dat"),
        new("FLK","ArcLegacy|GameRes.Formats.Liddell.FlkOpener",[],".flk"),
        new("ML2","ArcLegacy|GameRes.Formats.Mina.Ml2Opener",Convert.FromHexString("4D4C3230"),""),
        new("PAC/PLANTECH","ArcLegacy|GameRes.Formats.PlanTech.PacOpener",[],".pac"),
        new("BCD","ArcLegacy|GameRes.Formats.Ransel.BcdOpener",Convert.FromHexString("42696E617279436F6D62696E6544617461"),""),
        new("ARC/TYPES","ArcLegacy|GameRes.Formats.Types.ArcOpener",[],".arc"),
        new("ARC/WITCH","ArcLegacy|GameRes.Formats.Witch.ArcOpener",Convert.FromHexString("41524320"),""),
        new("DAT/yanepkEx","ArcLegacy|GameRes.Formats.Yaneurao.PackExOpener",Convert.FromHexString("79616E65706B4578"),""),
        new("DAT/yanepkDx","ArcLegacy|GameRes.Formats.Yaneurao.PackOpener",Convert.FromHexString("79616E65706B4478"),""),
        new("DAT/MIRIS","ArcFormats|GameRes.Formats.Miris.DatOpener",[],".dat"),
        new("DAT/W/VOICE","ArcLegacy|GameRes.Formats.Weapon.VoiceOpener",[],".dat"),
        new("DAT/YOUKAI/2","ArcFormats|GameRes.Formats.Youkai.SoundDatOpener",[],".dat"),
        new("DAT/YOUKAI/3","ArcFormats|GameRes.Formats.Youkai.VoiceDatOpener",[],".dat"),
        new("BND/IDX","ArcLegacy|GameRes.Formats.Tetratech.BndOpener",[],".bnd"),
        new("PAC/IDX","ArcLegacy|GameRes.Formats.Pochette.PacOpener",[],".pac"),
        new("WSM1","ArcFormats|GameRes.Formats.Will.Wsm1Opener",Convert.FromHexString("57534D31"),""),
        new("AM2","ArcFormats|GameRes.Formats.Valkyria.Am2Opener",[],".am2"),
        new("ALD","ArcFormats|GameRes.Formats.AliceSoft.AldOpener",[],".ald"),
        new("AOIMY/UNICODE","ArcFormats|GameRes.Formats.Aoi.AoiMyUnicodeOpener",Convert.FromHexString("41004F0049004D005900300031000000"),""),
        new("VFS/AOI","ArcFormats|GameRes.Formats.Aoi.VfsOpener",[],".vfs"),
        new("DSK/PFT","ArcFormats|GameRes.Formats.Abogado.DskOpener",[],".dsk"),
        new("PAK/SYSTEM21","ArcLegacy|GameRes.Formats.System21.PakOpener",[],".pak"),
        new("GPC","ArcFormats|GameRes.Formats.Eushully.GpcOpener",[],".gpc"),
        new("SNR","ArcFormats|GameRes.Formats.Eushully.SnrOpener",[],".snr"),
        new("HIM4","ArcFormats|GameRes.Formats.SHSystem.Him4Opener",Convert.FromHexString("48696D34"),""),
        new("HIM5","ArcFormats|GameRes.Formats.SHSystem.Him5Opener",[],".hxp"),
        new("DDP2","ArcFormats|GameRes.Formats.DDSystem.Ddp2Opener",Convert.FromHexString("44445032"),""),
        new("DDP3","ArcFormats|GameRes.Formats.DDSystem.Ddp3Opener",Convert.FromHexString("44445033"),""),
        new("DAT/EGO/1","ArcFormats|GameRes.Formats.Ego.DatOpener",[],".dat"),
        new("DAT/LNK2","ArcFormats|GameRes.Formats.Ail.Lnk2Opener",Convert.FromHexString("4C4E4B32"),""),
        new("AOIMY","ArcFormats|GameRes.Formats.Aoi.AoiMyOpener",Convert.FromHexString("414F494D59303100"),""),
        new("AOS","ArcFormats|GameRes.Formats.Lilim.AosOpener",[],".aos"),
        new("AOSv2","ArcFormats|GameRes.Formats.Lilim.Aos2Opener",[],".aos"),
        new("FGA","ArcFormats|GameRes.Formats.Lilim.FgaOpener",[],".fga"),
        new("BIN/Dogenzaka/2","ArcFormats|GameRes.Formats.Dogenzaka.GamedatOpener",[],".bin"),
        new("MGPK0","ArcFormats|GameRes.Formats.Mg.Mgpk0Opener",Convert.FromHexString("4D47504B"),""),
        new("ARC/Xuse","ArcFormats|GameRes.Formats.Xuse.ArcOpener",Convert.FromHexString("4D494B4F"),""),
        new("060/POG","ArcFormats|GameRes.Formats.Ads.PogOpener",Convert.FromHexString("504F4700"),""),
        new("A98","ArcFormats|GameRes.Formats.AdPack.PakOpener",[],".pak"),
        new("AVC","ArcFormats|GameRes.Formats.AVC.DatOpener",[],".dat"),
        new("AFA","ArcFormats|GameRes.Formats.AliceSoft.AfaOpener",Convert.FromHexString("41464148"),""),
        new("DAT/CSPACK","ArcFormats|GameRes.Formats.CatSystem.DatOpener",Convert.FromHexString("43735061636B32"),""),
        new("DAT/CIRCUS","ArcFormats|GameRes.Formats.Circus.DatOpener",[],".dat"),
        new("256/DMOTION","ArcLegacy|GameRes.Formats.DMotion.PakOpener",Convert.FromHexString("5041434B46494C4531303044415441"),""),
        new("DAT/AI5WIN","ArcFormats|GameRes.Formats.Elf.DatAI5Opener",[],".dat"),
        new("BIN/ESC-ARC","ArcFormats|GameRes.Formats.Escude.BinOpener",Convert.FromHexString("4553432D415243"),""),
        new("ALF","ArcFormats|GameRes.Formats.Eushully.AlfOpener",[],".alf"),
        new("GRP/EXHIBIT","ArcFormats|GameRes.Formats.ExHibit.GrpOpener",[],".grp"),
        new("DAT/HOT","ArcLegacy|GameRes.Formats.Hdl.HotOpener",Convert.FromHexString("484F5400"),".dat|.hot"),
        new("ARCC","ArcFormats|GameRes.Formats.Hexenhaus.ArcOpener",Convert.FromHexString("41524343"),""),
        new("PX/LEAF","ArcFormats|GameRes.Formats.Leaf.PxOpener",[],".px"),
        new("DAT/PAPRIKA","ArcLegacy|GameRes.Formats.Paprika.PkDatOpener",[],".dat"),
        new("CMB/VOICE","ArcLegacy|GameRes.Formats.PineSoft.CmbAudioOpener",[],".cmb"),
        new("ABMP7","ArcFormats|GameRes.Formats.Qlie.Abmp7Opener",Convert.FromHexString("41424D503700"),""),
        new("SERAPH/VOICE","ArcFormats|GameRes.Formats.Seraphim.VoiceDatOpener",[],".dat"),
        new("VSD/AI5WIN","ArcFormats|GameRes.Formats.Silky.VsdOpener",Convert.FromHexString("56534431"),""),
        new("TCD1","ArcFormats|GameRes.Formats.TopCat.Tcd1Opener",Convert.FromHexString("54434431"),""),
        new("UCA","ArcLegacy|GameRes.Formats.WestGate.UcaOpener",Convert.FromHexString("00000000"),".uca|.arc"),
        new("USF","ArcLegacy|GameRes.Formats.WestGate.UsfOpener",[],".alh|.usf|.udc|.uwb|.arc"),
        new("UWF","ArcLegacy|GameRes.Formats.WestGate.UwfOpener",[],".uwf|.arc"),
        new("PAC/SOFTPAL","ArcFormats|GameRes.Formats.Softpal.PacOpener",[],".pac"),
        new(Hg2Image.ArchiveKey,Hg2Image.ArchiveOwner,Convert.FromHexString("48472D32"),""),
        new("MAJIRO","ArcFormats|GameRes.Formats.Majiro.ArcOpener",Convert.FromHexString("4D616A69726F41726356"),".arc"),
        new("FJSYS","ArcFormats|GameRes.Formats.NSystem.FjsysOpener",Convert.FromHexString("464A53595353"),""),
        new("PAK/IPAC","ArcFormats|GameRes.Formats.BaseUnit.PakOpener",Convert.FromHexString("49504143"),""),
        new("PAC/HED","ArcFormats|GameRes.Formats.DigitalWorks.PacOpener",Convert.FromHexString("505041432D504143"),""),
        new("IGA","ArcFormats|GameRes.Formats.Noesis.IgaOpener",Convert.FromHexString("49474130"),""),
        new("ARC/WillV2","ArcFormats|GameRes.Formats.Will.Arc2Opener",[],".arc|.ar2"),
        new("ARC/Will","ArcFormats|GameRes.Formats.Will.ArcOpener",[],".arc"),
        new("TLZ","ArcFormats|GameRes.Formats.Otemoto.TlzOpener",Convert.FromHexString("544C5A31"),""),
        new("ARC0","ArcFormats|GameRes.Formats.Mixwill.Arc0Opener",Convert.FromHexString("41524330"),""),
        new("XFL","ArcFormats|GameRes.Formats.Liar.XflOpener",Convert.FromHexString("4C420100"),""),
        new("PKWV","ArcFormats|GameRes.Formats.Crowd.PkwOpener",Convert.FromHexString("504B5756"),".pck"),
        new("PAK/NITRO+","ArcFormats|GameRes.Formats.NitroPlus.PakOpener",[],".pak"),
        new("CPK","ArcFormats|GameRes.Formats.Cri.CpkOpener",Convert.FromHexString("43504B20"),""),
        new("ARC/DAF","ArcFormats|GameRes.Formats.Cadath.DafOpener",Convert.FromHexString("4441461A"),""),
        new("PAC/ADS","ArcFormats|GameRes.Formats.Ads.PacOpener",[],".pac"),
        new("AAR","ArcFormats|GameRes.Formats.AliceSoft.AarOpener",Convert.FromHexString("41415200"),""),
        new("AMI","ArcFormats|GameRes.Formats.Amaterasu.AmiOpener",Convert.FromHexString("414D4900"),""),
        new("PK/BANANA","ArcFormats|GameRes.Formats.Banana.PkOpener",[],".pk|.dat"),
        new("PAK/CHERRY","ArcFormats|GameRes.Formats.Cherry.PakOpener",[],".pak"),
        new("PAK/CHERRY2","ArcFormats|GameRes.Formats.Cherry.Pak2Opener",Convert.FromHexString("434845525259205041434B20"),""),
        new("FPK","ArcFormats|GameRes.Formats.CandySoft.FpkOpener",[],".fpk"),
        new("TPF","ArcFormats|GameRes.Formats.Giga.TpfOpener",Convert.FromHexString("5450462046494C45"),""),
        new("AAP","ArcLegacy|GameRes.Formats.Aquarium.AapOpener",Convert.FromHexString("4650415243313000"),""),
        new("AST","ArcFormats|GameRes.Formats.AST.ArcOpener",Convert.FromHexString("415243"),""),
        new("ARC/ADVENGINE","ArcFormats|GameRes.Formats.Abel.ArcOpener",Convert.FromHexString("61726300"),""),
        new("PAK/ABOGADO","ArcFormats|GameRes.Formats.Abogado.PakOpener",[],".pak"),
        new("ARC/CARRIERE","ArcFormats|GameRes.Formats.Carriere.ArcOpener",Convert.FromHexString("879B948F9A919E86"),""),
        new("BIN/Dogenzaka","ArcFormats|GameRes.Formats.Dogenzaka.BinOpener",[],".bin"),
        new("GAMEDAT","ArcFormats|GameRes.Formats.Pajamas.DatOpener",Convert.FromHexString("47414D4544415420504143"),""),
        new("ARC/AI6WIN","ArcFormats|GameRes.Formats.Silky.Ai6Opener",[],".arc"),
        new("SZS","ArcFormats|GameRes.Formats.Slg.SzsOpener",Convert.FromHexString("535A5331"),""),
        new("PAK0/EGO","ArcFormats|GameRes.Formats.Ego.Pak0Opener",Convert.FromHexString("50414B30"),""),
        new("FL4/AARU","ArcLegacy|GameRes.Formats.Aaru.Fl4Opener",Convert.FromHexString("464C342E30"),""),
        new("LIB/SYSTEM98","ArcLegacy|GameRes.Formats.System98.LibOpener",Convert.FromHexString("4C696230"),""),
        new("GsPack","ArcFormats|GameRes.Formats.Gs.PakOpener",[],".pak|.dat|.pa_"),
        new("GsData","ArcFormats|GameRes.Formats.Gs.DatOpener",Convert.FromHexString("477353594D424F4C3542494E44415441"),""),
        new("ARC/LIN2","ArcFormats|GameRes.Formats.Kaguya.Lin2Opener",Convert.FromHexString("4C494E32"),""),
        new("ARC/UF01","ArcFormats|GameRes.Formats.Kaguya.UfOpener",Convert.FromHexString("55463031"),""),
        new("PAK/LAC","ArcFormats|GameRes.Formats.Leaf.PakOpener",Convert.FromHexString("4C414300"),""),
        new("ARC/AR","ArcFormats|GameRes.Formats.PalmTree.ArcOpener",Convert.FromHexString("41520304"),".arc"),
        new("ARC/ARI","ArcFormats|GameRes.Formats.Kaguya.ArcOpener",Convert.FromHexString("57464C31"),".arc"),
        new("ARC/LINK","ArcFormats|GameRes.Formats.Kaguya.LinkOpener",Convert.FromHexString("4C494E4B"),".arc"),
        new("GAF/ORIGIN","ArcFormats|GameRes.Formats.Origin.GafOpener",[],"","gaf"),
        new("C24/FRAMES","ArcFormats|GameRes.Formats.Foster.C24Opener",Convert.FromHexString("43323400"),""),
        new("C25/FRAMES","ArcFormats|GameRes.Formats.Foster.C25Opener",Convert.FromHexString("43323500"),""),
        new("PACK/FACTOR","ArcLegacy|GameRes.Formats.Factor.PackOpener",[],""),
        new("PAK/NEKOPUNCH","ArcFormats|GameRes.Formats.Nekopunch.PakOpener",Convert.FromHexString("5041434B"),".pak"),
        new("EPK","ArcFormats|GameRes.Formats.Tama.PakOpener",Convert.FromHexString("45504B20"),""),
        new("ARCX","ArcFormats|GameRes.Formats.ArcX.ArcOpener",Convert.FromHexString("41524358"),".arc"),
        new("DAT/TASKFORCE","ArcFormats|GameRes.Formats.Taskforce.DatOpener",Convert.FromHexString("74736B666F726365"),""),
        new("PAK/ASURA","ArcLegacy|GameRes.Formats.Asura.PakOpener",Convert.FromHexString("417375726150616B"),".dat"),
        new("LAC","ArcFormats|GameRes.Formats.Leaf.LacOpener",Convert.FromHexString("4C414300"),""),
        new("NPP","ArcFormats|GameRes.Formats.NitroPlus.NppOpener",Convert.FromHexString("6E697450"),""),
        new("KAR","ArcFormats|GameRes.Formats.Cadath.KarOpener",Convert.FromHexString("4B415200"),".bin"),
        new("NFS","ArcFormats|GameRes.Formats.Nags.NfsOpener",[],".nfs|.dat"),
        new("PAC1","ArcFormats|GameRes.Formats.Riddle.PacOpener",Convert.FromHexString("50414331"),".pac"),
        new("DAT/FWA","ArcLegacy|GameRes.Formats.Nug.FwaOpener",Convert.FromHexString("31415746"),""),
        new("PAC/PENGUIN","ArcLegacy|GameRes.Formats.PenguinWorks.PacOpener",[],".pac"),
        new("SDA/yane","ArcLegacy|GameRes.Formats.Yaneurao.SdaOpener",Convert.FromHexString("535144415243"),""),
        new("PAK/SP","ArcFormats|GameRes.Formats.BlackRainbow.SpPakOpener",[],""),
        new("DAT/BK","ArcFormats|GameRes.Formats.Maika.BkOpener",[],".dat"),
        new("DAT/MK","ArcLegacy|GameRes.Formats.Witch.DatOpener",Convert.FromHexString("4D4B1400"),""),
        new("ARC/LIBIDO","ArcLegacy|GameRes.Formats.Libido.ArcOpener",[],".arc"),
        new("BIN/EBG_SYSTEM","ArcLegacy|GameRes.Formats.EbgSystem.BinOpener",[],".bin","0000.bin"),
        new("ANM/KAGUYA","ArcFormats|GameRes.Formats.Kaguya.AnmOpener",Convert.FromHexString("414E3030"),".anm"),
        new("AN10/KAGUYA","ArcFormats|GameRes.Formats.Kaguya.An10Opener",Convert.FromHexString("414E3130"),".anm"),
        new("AN20/KAGUYA","ArcFormats|GameRes.Formats.Kaguya.An20Opener",Convert.FromHexString("414E3230"),".anm"),
        new("AN21/KAGUYA","ArcFormats|GameRes.Formats.Kaguya.An21Opener",Convert.FromHexString("414E3231"),".anm"),
        new("PLT/KAGUYA","ArcFormats|GameRes.Formats.Kaguya.Pl00Opener",Convert.FromHexString("504C3030"),".plt"),
        new("PL10","ArcFormats|GameRes.Formats.Kaguya.Pl10Opener",Convert.FromHexString("504C3130"),".plt"),
        new("ARK","ArcFormats|GameRes.Formats.Irrlicht.ArkOpener",[],".ark"),
        new("DNS","ArcFormats|GameRes.Formats.DarkNiteSystem.DnsOpener",[],".dns"),
        new("DET","ArcFormats|GameRes.Formats.uGOS.DetOpener",[],".det"),
        new("BIN/ODIO","ArcFormats|GameRes.Formats.Hexenhaus.BinOpener",Convert.FromHexString("4F44494F"),".bin"),
        new("DAT/YOUKAI/1","ArcFormats|GameRes.Formats.Youkai.GrpDatOpener",[],".dat"),
        new("WAR2/SAS5","ArcFormats|GameRes.Formats.Sas5.War2Opener",Convert.FromHexString("77617232"),".war"),
        new("WAR/SAS5","ArcFormats|GameRes.Formats.Sas5.WarOpener",Convert.FromHexString("77617220"),".war"),
        new("SCN/ARCH","ArcFormats|GameRes.Formats.Seraphim.Scn95Opener",[],".dat","SCNPAC.DAT"),
        new("SERAPH/SCN","ArcFormats|GameRes.Formats.Seraphim.ScnOpener",[],".dat","SCNPAC.DAT"),
        new("PD/3","ArcFormats|GameRes.Formats.Fs.Pd3Opener",[],".pd"),
        new("WVB","ArcFormats|GameRes.Formats.Xuse.WvbOpener",[],".wvb"),
        new("MBL/GRA","ArcFormats|GameRes.Formats.Marble.GraMblOpener",[],".mbl","mg_gra.mbl"),
        new("GRP/MINK","ArcLegacy|GameRes.Formats.Mink.GrpOpener",[],""),
        new("WSM0","ArcFormats|GameRes.Formats.Will.Wsm0Opener",Convert.FromHexString("57534D30"),".wsm"),
        new("WSM2","ArcFormats|GameRes.Formats.Will.Wsm2Opener",Convert.FromHexString("57534D"),".wsm"),
        new("GR2/PACK","ArcFormats|GameRes.Formats.UMeSoft.Gr2Opener",Convert.FromHexString("5041434B"),".gr2|.vic|.pac"),
        new("DAT/ARC2","ArcFormats|GameRes.Formats.CsWare.Arc2Opener",Convert.FromHexString("61726332"),""),
        new("AWF","ArcFormats|GameRes.Formats.Silky.AwfOpener",[],".awf"),
        new("DAT/AIR","ArcFormats|GameRes.Formats.Adobe.DatOpener",[],".dat"),
        new("MBF","ArcFormats|GameRes.Formats.Will.MbfOpener",Convert.FromHexString("4D4246"),""),
        new("CP3/FRAMES","ArcFormats|GameRes.Formats.Seraphim.Cp3Opener",Convert.FromHexString("43503358"),""),
        new("CAB","ArcExtra|GameRes.Formats.Microsoft.CabOpener",Convert.FromHexString("4D534346"),".cab"),
        new("ASAR","ArcFormats|GameRes.Formats.Chromium.AsarOpener",Convert.FromHexString("04000000"),".asar"),
        new("PAK/MAGI","ArcFormats|GameRes.Formats.Magi.PakOpener",[],".pak"),
        new("VFS/VNSYSTEM","ArcFormats|GameRes.Formats.VnSystem.VfsOpener",Convert.FromHexString("5646532046696C65"),""),
        new("PKG","ArcFormats|GameRes.Formats.Yatagarasu.PkgOpener",[],".pkg"),
        new("PKG/2","ArcFormats|GameRes.Formats.Yatagarasu.Pkg2Opener",[],".pkg"),
        new("DAT/LAZYCREW","ArcLegacy|GameRes.Formats.Lazycrew.DatOpener",[],""),
        new("DAT/ACTGS","ArcFormats|GameRes.Formats.Actgs.DatOpener",[],".dat"),
        new("CG/ACTGS","ArcFormats|GameRes.Formats.Actgs.CgOpener",[],".dat|.cg"),
        new("CG/ACTGS/2","ArcFormats|GameRes.Formats.Actgs.ArcCgOpener",[],".dat|.cg"),
        new("PD","ArcFormats|GameRes.Formats.Fs.PdOpener",Convert.FromHexString("5061636B"),".pd"),
        new("PD/2","ArcFormats|GameRes.Formats.Fs.FlyingShinePdOpener",Convert.FromHexString("466C79696E675368696E65504446696C6500"),".pd"),
        new("DAT/AGS","ArcFormats|GameRes.Formats.Ags.DatOpener",Convert.FromHexString("7061636B"),".dat"),
        new("DATA/UCOM","ArcFormats|GameRes.Formats.Ucom.DataOpener",Convert.FromHexString("5046"),"","data02"),
        new("PAN","ArcLegacy|GameRes.Formats.Pan.PanOpener",Convert.FromHexString("50616E2076657220312E3030"),".pan"),
        new("CDT/UMA","ArcLegacy|GameRes.Formats.Uma.CdtOpener",[],".cdt|.spt"),
        new("SDT/UMA","ArcLegacy|GameRes.Formats.Uma.SdtOpener",[],".sdt"),
        new("PAC/TMR-HIRO","ArcFormats|GameRes.Formats.TmrHiro.PacOpener",[],".pac"),
        new("PAC/UMPK","ArcFormats|GameRes.Formats.Umut.PakOpener",Convert.FromHexString("554D504B30303031"),""),
        new("PK/B-ROOM/E","ArcLegacy|GameRes.Formats.BRoom.EncryptedPkOpener",[],".pk|.pak"),
        new("CPC","ArcLegacy|GameRes.Formats.BRoom.CpcOpener",Convert.FromHexString("43504347"),""),
        new("DAT/0verflow","ArcFormats|GameRes.Formats.GameSystem.DatOpener",[],".dat"),
        new("DAT/UNKNOWN","ArcLegacy|GameRes.Formats.Unknown.DatOpener",[],".dat"),
        new("ARC/AI5WIN","ArcFormats|GameRes.Formats.Elf.ArcAI5Opener",[],".arc"),
        new("DXA","ArcFormats|GameRes.Formats.DxLib.DxOpener",[],".dxa|.hud|.usi|.med|.dat|.bin|.bcx|.wolf"),
        new("BIN/DXLIB","ArcFormats|GameRes.Formats.DxLib.Dx8Opener","DX\x08\0"u8.ToArray(),".dxa|.hud|.usi|.med|.dat|.bin|.bcx|.wolf"),
        new("PCF","ArcFormats|GameRes.Formats.Primel.PcfOpener","PackCode"u8.ToArray(),".pcf"),
        new("PAK/EAGLS","ArcFormats|GameRes.Formats.Eagls.PakOpener",[],".pak"),
        new("MED","ArcFormats|GameRes.Formats.DxLib.MedOpener","MD"u8.ToArray(),".med"),
        new("PCK/TAMAMO","ArcFormats|GameRes.Formats.Tamamo.PckOpener","PACK_FILE001"u8.ToArray(),""),
        new("MGPK","ArcFormats|GameRes.Formats.Mg.MgpkOpener","MGPK"u8.ToArray(),""),
        new("TAC","ArcFormats|GameRes.Formats.Tanuki.TacOpener","TArc"u8.ToArray(),""),
        new("PAK/VC","ArcFormats|GameRes.Formats.Circus.VcPakOpener",[0x82,0x75,0x82,0x62],""),
        new("AR2","ArcFormats|GameRes.Formats.Leaf.Ar2Opener","ar21"u8.ToArray(),""),
        new("PAK/KCAP","ArcFormats|GameRes.Formats.Leaf.KcapOpener","KCAP"u8.ToArray(),""),
        new("GPC7","ArcFormats|GameRes.Formats.SuperNekoX.GpcOpener","Gpc7"u8.ToArray(),".gpc"),
        new("BIN/OZ","ArcFormats|GameRes.Formats.Patisserie.BinOpener",[79,90,0,1,79,70,83,84],".bin"),
        new("PAC/DAI","ArcFormats|GameRes.Formats.DaiSystem.PacOpener","DAI_SYSTEM_01000"u8.ToArray(),""),
        new("MGS","ArcFormats|GameRes.Formats.Megu.MgsOpener","MGS"u8.ToArray(),""),
        new("YK/KOEI","ArcLegacy|GameRes.Formats.Koei.YkOpener",[],".yk"),
        new("DAT/WEAPON","ArcLegacy|GameRes.Formats.Weapon.DatOpener",[],".dat"),
        new("BIN/UME","ArcLegacy|GameRes.Formats.UMeSoft.BinOpener",[],".bin"),
        new("LAX","ArcFormats|GameRes.Formats.Lambda.LaxOpener","$LapH__"u8.ToArray(),""),
        new("ARC/FOMA","ArcLegacy|GameRes.Formats.Foma.ArcOpener",[],".arc"),
        new("BIN/ACPXPK","ArcFormats|GameRes.Formats.FVP.BinOpener","ACP"u8.ToArray(),".bin"),
        new("DAT/PCG","ArcFormats|GameRes.Formats.Groover.DatOpener",[],".dat"),
        new("PCD/IMAGE","ArcLegacy|GameRes.Formats.Witch.ImageDataOpener","IMAGEDATE "u8.ToArray(),""),
        new("DAT/FLK","ArcLegacy|GameRes.Formats.SplushWave.DatOpener","FLK\0"u8.ToArray(),""),
        new("BIN/HED","ArcFormats|GameRes.Formats.Elf.PakOpener",[],".bin"),
        new("BIN/RAIN","ArcLegacy|GameRes.Formats.Rain.BinOpener",[],".bin"),
        new("DAT/JAM","ArcFormats|GameRes.Formats.JamCreation.DatOpener",[],".dat"),
        new("UNITY/FS","ArcFormats|GameRes.Formats.Unity.UnityFSOpener","UnityFS\0"u8.ToArray(),""),
        new("BIN/IDX","ArcFormats|GameRes.Formats.Unity.BinOpener",[],".bin"),
        new("ASSETS/UNITY","ArcFormats|GameRes.Formats.Unity.UnityAssetOpener",[],""),
        new("BYTES/UNITY","ArcFormats|GameRes.Formats.Unity.BytesOpener",[],".bytes"),
        new("DSM/UNITY","ArcFormats|GameRes.Formats.Unity.DsmOpener",Convert.FromHexString("EFBBBF"),".dsm","data.dsm"),
        new("PAC/NEXAS","ArcFormats|GameRes.Formats.NeXAS.PacOpener","PAC"u8.ToArray(),""),
        new("DPM","ArcFormats|GameRes.Formats.HSP.DpmOpener","DPMX"u8.ToArray(),""),
        new("SPACK","ArcFormats|GameRes.Formats.SPack.DatOpener","SPack\0"u8.ToArray(),""),
        new("DAT/OMI","ArcLegacy|GameRes.Formats.Omi.DatOpener",[],"","scrdat"),
        new("PCS","ArcFormats|GameRes.Formats.CsWare.PcsOpener","PCCS"u8.ToArray(),""),
        new("PAK/AGSI","ArcFormats|GameRes.Formats.FC01.PakOpener",[],".pak|.dat|.bin"),
        new("BDT","ArcFormats|GameRes.Formats.FC01.BdtOpener",[],".bdt"),
        new("PKK","ArcLegacy|GameRes.Formats.Electriciteit.PkkOpener",Convert.FromHexString("6ECD5E"),".pkk|.skn"),
        new("DAT/CATF","ArcLegacy|GameRes.Formats.SystemAqua.DatOpener","CATF"u8.ToArray(),""),
        new("ADS","ArcFormats|GameRes.Formats.BlackRainbow.AdsOpener",[],".ads"),
        new("NPF","ArcFormats|GameRes.Formats.Nonono.NpfOpener","PACK"u8.ToArray(),""),
        new("GPK/STACK","ArcFormats|GameRes.Formats.Stack.GpkOpener",[],".gpk"),
        new("ARC/REC","ArcFormats|GameRes.Formats.Speed.ArcOpener",[],".arc"),
        new("ARC/LSD","ArcFormats|GameRes.Formats.Gss.LsdOpener",[],".arc"),
        new("SDA/SD","ArcLegacy|GameRes.Formats.SquadraD.SdaOpener",Convert.FromHexString("534100"),".sda"),
        new("PK/IVORY","ArcFormats|GameRes.Formats.Ivory.PakOpener",Convert.FromHexString("66504B"),""),
        new("SG/cOBJ","ArcFormats|GameRes.Formats.Ivory.SgOpener",Convert.FromHexString("66534758"),""),
        new("IAF/MULTI","ArcFormats|GameRes.Formats.Triangle.IafOpener",[],".iaf"),
        new("CHR/TIGERMAN/FRAMES","ArcLegacy|GameRes.Formats.Tigerman.ChrOpener",[],".chr|.cls|.ev"),
        new("ARCG","ArcFormats|GameRes.Formats.Will.ArcGOpener",Convert.FromHexString("41524347"),".arc|.bmx|.scb|.vpk"),
        new("ARC/~ARCHIVE","ArcFormats|GameRes.Formats.Carriere.ScenarioArcOpener",Convert.FromHexString("BEADBCB7B6A9BAFF"),""),
        new("ARC/arcx","ArcLegacy|GameRes.Formats.Pinpai.ArcOpener",Convert.FromHexString("61726378"),""),
        new("DAT/SAKURA","ArcFormats|GameRes.Formats.StudioSakura.DatOpener",[],".dat"),
        new("BIN/MUGI","ArcFormats|GameRes.Formats.Mugi.BinOpener",[],".bin"),
        new("DAT/NekoSDK","ArcFormats|GameRes.Formats.NekoSDK.DatOpener",[],".dat"),
        new("CDT","ArcFormats|GameRes.Formats.Nejii.CdtOpener",[],".cdt|.pdt|.vdt|.ovd"),
        new("IFL","ArcFormats|GameRes.Formats.Silky.IflOpener",Convert.FromHexString("49464C53"),""),
        new("DL1","ArcLegacy|GameRes.Formats.Csware.Dl1Opener",Convert.FromHexString("444C312E301A"),""),
        new("BIN/ARC1","ArcLegacy|GameRes.Formats.Alterna.BinOpener",[],".bin"),
        new("TTD/MORNING","ArcFormats|GameRes.Formats.Morning.TtdOpener",Convert.FromHexString("2E465243"),""),
        new("TTD/MELONPAN","ArcLegacy|GameRes.Formats.Melonpan.TtdOpener",Convert.FromHexString("57435700"),""),
        new("DAT/DJSYSTEM","ArcFormats|GameRes.Formats.DjSystem.DatOpener",Convert.FromHexString("46494C45434D422D444154412D4C4953542D494E0A"),""),
        new("DAT/YaneSDK","ArcFormats|GameRes.Formats.YaneSDK.PakOpener",[],".dat"),
        new("PAC/MyAdv","ArcFormats|GameRes.Formats.MyAdv.PacOpener",[],".pac"),
        new("PMX","ArcFormats|GameRes.Formats.ScenePlayer.PmxOpener",Convert.FromHexString("59"),".pmx"),
        new("IKS","ArcFormats|GameRes.Formats.X.IksOpener",Convert.FromHexString("4E505352"),""),
        new("SND","ArcFormats|GameRes.Formats.Eushully.SndOpener",[],".snd"),
        new("NCL/URAN","ArcLegacy|GameRes.Formats.Uran.NclOpener",[],".ncl"),
        new("PBX","ArcFormats|GameRes.Formats.Terios.PbxOpener",Convert.FromHexString("50616E646F72612E626F7800"),""),
        new("SPC/CRI","ArcFormats|GameRes.Formats.Cri.SpcOpener",[],".spc"),
        new("WIP/MULTI","ArcFormats|GameRes.Formats.Will.WipOpener",Convert.FromHexString("57495046"),".wip|.wi0|.msk|.mos"),
        new("PNA","ArcFormats|GameRes.Formats.Will.PnaOpener",Convert.FromHexString("504E4150"),""),
        new("FG","ArcFormats|GameRes.Formats.FrontWing.FgOpener",Convert.FromHexString("46574749"),""),
        new("CHR/GAMESYSTEM","ArcFormats|GameRes.Formats.GameSystem.ChrOpener",[],".chr"),
        new("ABMP/QLIE","ArcFormats|GameRes.Formats.Qlie.AbmpOpener",Convert.FromHexString("61626D7031"),".b"),
        new("MNG/FRAMES","ArcFormats|GameRes.Formats.MngOpener",Convert.FromHexString("8A4D4E470D0A1A0A"),""),
        new("DM","ArcLegacy|GameRes.Formats.DigitalMonkey.DmOpener",[],".dm"),
        new("PAC/TERIOS","ArcFormats|GameRes.Formats.Entis.PacOpener",[],".pac"),
        new("AR2/NEON","ArcLegacy|GameRes.Formats.Neon.Ar2Opener",[],".ar2"),
        new("AR2/IDX","ArcLegacy|GameRes.Formats.Kasane.Ar2Opener",[],".ar2"),
        new("WAG/IAF","ArcFormats|GameRes.Formats.Hexenhaus.WagOpener",Convert.FromHexString("4941465F"),".wag"),
        new("PCD/NEJII","ArcFormats|GameRes.Formats.Nejii.PcdOpener",[],".pcd"),
        new("PAK/MINA/BMP","ArcLegacy|GameRes.Formats.Mina.BmpPakOpener",[],".pak"),
        new("PAK/MINA/SPT","ArcLegacy|GameRes.Formats.Mina.ScriptPakOpener",[],".pak","script.pak"),
        new("PAK/MINA/WAV","ArcLegacy|GameRes.Formats.Mina.WavPakOpener",[],".pak"),
        new("ABB/RAW","ArcFormats|GameRes.Formats.Patisserie.RawOpener",Convert.FromHexString("52415704"),".raw"),
        new("FA2","ArcFormats|GameRes.Formats.Foster.Fa2Opener",Convert.FromHexString("46413200"),""),
        new("EP1","ArcLegacy|GameRes.Formats.Ebisu.Ep1Opener",Convert.FromHexString("45503100"),""),
        new("LB5","ArcLegacy|GameRes.Formats.Jupiter.Lb5Opener",[],".lb5"),
        new("CHR/AIRYU","ArcLegacy|GameRes.Formats.Airyu.ChrOpener",[],".chr"),
        new("ABM/FRAMES","ArcFormats|GameRes.Formats.Lilim.AbmOpener",Convert.FromHexString("424D"),".abm"),
        new("H/Xuse","ArcFormats|GameRes.Formats.Xuse.HOpener",[],""),
        new("BG/Xuse","ArcFormats|GameRes.Formats.Xuse.BgOpener",[],""),
        new("DAT/CRG","ArcLegacy|GameRes.Formats.Rhss.PakOpener",Convert.FromHexString("43524700"),""),
        new("ZLK","ArcLegacy|GameRes.Formats.Nyoken.ZlkOpener",Convert.FromHexString("5A4C4B20"),""),
        new("GX","ArcFormats|GameRes.Formats.Scoop.GxOpener",Convert.FromHexString("504152524F54312E30"),".gx|.fx|.vx"),
        new("MFS","ArcFormats|GameRes.Formats.ClickTeam.MfOpener",Convert.FromHexString("7777777749874712"),""),
        new("QPK","ArcFormats|GameRes.Formats.Psp.PakOpener",Convert.FromHexString("51504B00"),".qpk"),
        new("DAT/CPN","ArcLegacy|GameRes.Formats.Marron.DatOpener",[],".dat"),
        new("BND","ArcLegacy|GameRes.Formats.ShapeShifter.BndOpener",[],".bnd"),
        new("ARC/Tactics/0","ArcFormats|GameRes.Formats.Tactics.YuOpener",[],".arc|.dat"),
        new("PAK/MELTY","ArcFormats|GameRes.Formats.BlackRainbow.PakOpener",[],".pak"),
        new("MCD/TSD","ArcLegacy|GameRes.Formats.Tsd.McdOpener",Convert.FromHexString("4F4C4820666F722057696E"),""),
        new("GXP","ArcFormats|GameRes.Formats.Astronauts.PakOpener",Convert.FromHexString("47585000"),""),
        new("PACKDAT","ArcFormats|GameRes.Formats.SystemEpsylon.PakOpener",Convert.FromHexString("5041434B4441542E"),".dat|.pak"),
        new("BIN/RFIL","ArcFormats|GameRes.Formats.TechGian.BinOpener",Convert.FromHexString("5246494C"),""),
        new("CPZ1","ArcFormats|GameRes.Formats.Purple.Cpz1Opener",Convert.FromHexString("43505A31"),".cpz"),
        new("DAT/electr","ArcLegacy|GameRes.Formats.Electriciteit.DatOpener",[],".dat"),
        new("DAT/SGS","ArcLegacy|GameRes.Formats.Sogna.SgsDatOpener",Convert.FromHexString("5347532E44415420312E3030"),""),
        new("CG/PARSLEY/2","ArcFormats|GameRes.Formats.Parsley.CgV2Opener",[],"","CG"),
        new("YK/RUNE","ArcLegacy|GameRes.Formats.Rune.YkOpener",Convert.FromHexString("000000000000000000000000"),".yk"),
        new("RLZ","ArcLegacy|GameRes.Formats.Dice.RlzOpener",Convert.FromHexString("524C5A32"),""),
        new("PAC/EMIC","ArcFormats|GameRes.Formats.Emic.PacOpener",Convert.FromHexString("5041434B"),".pac"),
        new("MPK/HG","ArcLegacy|GameRes.Formats.Tako.MpkOpener",Convert.FromHexString("48472D"),""),
        new("BND/NMI","ArcLegacy|GameRes.Formats.Ponytail.BndOpener",Convert.FromHexString("42696E64207665722E30"),""),
        new("DAT/MPF2","ArcFormats|GameRes.Formats.Apricot.Mpf2Opener",Convert.FromHexString("4D504632"),""),
        new("SQZ","ArcFormats|GameRes.Formats.Musica.SqzOpener",Convert.FromHexString("53515A31"),""),
        new("RIO","ArcFormats|GameRes.Formats.Rugp.RioOpener",Convert.FromHexString("CD326E59"),""),
        new(MusicaPakArchive,"ArcFormats|GameRes.Formats.Musica.PakOpener",[],".pak"),
        new("IPQ","ArcFormats|GameRes.Formats.TechnoBrain.IpqOpener",Convert.FromHexString("52494646"),""),
        new("TAN/DO","ArcFormats|GameRes.Formats.Ikura.TanOpener",[],".tan"),
        new("S25/RIO","ArcFormats|GameRes.Formats.ShiinaRio.S25Opener",Convert.FromHexString("53323500"),""),
        new("CGD/SPIEL/FRAMES","ArcLegacy|GameRes.Formats.KApp.CgdOpener",Convert.FromHexString("737069656C313030"),""),
        new("MGR/FRAMES","ArcFormats|GameRes.Formats.Propeller.MgrOpener",[],".mgr"),
        new("BIN/?","ArcFormats|GameRes.Formats.Misc.BinOpener",[],".bin"),
        new("PAK/HCSYSTEM","ArcFormats|GameRes.Formats.HCSystem.PakOpener",Convert.FromHexString("5041434B"),""),
        new("DAT/YOX","ArcFormats|GameRes.Formats.Yox.DatOpener",Convert.FromHexString("594F5800"),".dat"),
        new("DAT/PITA","ArcLegacy|GameRes.Formats.BlackButterfly.DatOpener",Convert.FromHexString("50495441"),""),
        new("PK/UME","ArcFormats|GameRes.Formats.UMeSoft.PkOpener",[],".pk|.gpk|.tpk|.wpk|.mpk|.pk0|.pka|.pkb|.pkc|.pkd|.pke|.pkf"),
        new("DAT/ARCH","ArcFormats|GameRes.Formats.ArchAngel.DatOpener",[],".dat","ARCHPAC.DAT"),
        new("IMP","ArcFormats|GameRes.Formats.BlackRainbow.ImpOpener",[],""),
        new("SKA/SOHFU","ArcFormats|GameRes.Formats.Sohfu.SkaOpener",Convert.FromHexString("49504632"),""),
        new("NOR","ArcLegacy|GameRes.Formats.Sophia.NorOpener",[],""),
        new("ARF","ArcLegacy|GameRes.Formats.Logg.ArfOpener",[],".arf"),
        new("X/RARE","ArcLegacy|GameRes.Formats.Rare.XOpener",[],".x","PP.X"),
        new("NEKOPACK/4","ArcFormats|GameRes.Formats.NekoSDK.PakOpener",Convert.FromHexString("4E454B4F5041434B34"),".pak"),
        new("BMX/TRIANGLE","ArcFormats|GameRes.Formats.Triangle.BmxOpener",[],".bmx|.wax|.fx|.gx"),
        new("CGF","ArcFormats|GameRes.Formats.Triangle.CgfOpener",[],".cgf"),
        new("AM/Leaf","ArcFormats|GameRes.Formats.Leaf.AmOpener",Convert.FromHexString("616D3030"),".am"),
        new("A/Leaf","ArcFormats|GameRes.Formats.Leaf.AOpener",Convert.FromHexString("1EAF"),".a"),
        new("PAK/LEAF","ArcFormats|GameRes.Formats.Leaf.LeafPackOpener",Convert.FromHexString("4C4541465041434B"),""),
        new("DAT/CSWARE","ArcFormats|GameRes.Formats.CsWare.PakOpener",[],".dat"),
        new("VCT","ArcLegacy|GameRes.Formats.Unison.VctOpener",[],".vct"),
        new("FFA/DAT","ArcFormats|GameRes.Formats.Ffa.DatOpener",[],".dat"),
        new("PAK/Debonosu","ArcFormats|GameRes.Formats.Debonosu.PakOpener",Convert.FromHexString("50414B00"),".pak"),
        new("ANIM/MARBLE","ArcFormats|GameRes.Formats.Marble.AnimOpener",[],""),
        new("AMPV","ArcFormats|GameRes.Formats.BlueGale.AmvOpener",Convert.FromHexString("616D7056"),".amv"),
        new("ANI/PAZ","ArcFormats|GameRes.Formats.Musica.AniOpener",Convert.FromHexString("0001"),".ani"),
        new("PLA","ArcLegacy|GameRes.Formats.SquadraD.PlaOpener",Convert.FromHexString("506C612E"),""),
        new("PACK/DX","ArcFormats|GameRes.Formats.BlackRainbow.PackOpener",Convert.FromHexString("5041434B"),".pak"),
        new("CPZ2","ArcFormats|GameRes.Formats.Purple.Cpz2Opener",Convert.FromHexString("43505A32"),".cpz"),
        new("PAK/MORNING","ArcFormats|GameRes.Formats.Morning.PakOpener",Convert.FromHexString("8B8F6658"),""),
        new("NEKOPACK/3","ArcFormats|GameRes.Formats.Neko.Pak3Opener",Convert.FromHexString("4E454B4F5041434B"),".dat"),
        new("AXR","ArcFormats|GameRes.Formats.VnEngine.AxrOpener",Convert.FromHexString("41585265"),""),
        new("ARC/MICROVISION","ArcFormats|GameRes.Formats.MicroVision.ArcOpener",Convert.FromHexString("41524331"),".arc"),
        new("G/GML","ArcFormats|GameRes.Formats.GLib.GOpener",Convert.FromHexString("474D4C5F41524300"),".g|.xp"),
        new("PAK/MD002","ArcFormats|GameRes.Formats.AdvScripter.PakOpener",Convert.FromHexString("4D44303032"),".pak"),
        new("PKZ","ArcFormats|GameRes.Formats.Sviu.PkzOpener",Convert.FromHexString("504B5A30"),""),
        new("CG/DESERT","ArcFormats|GameRes.Formats.Parsley.DesertCgOpener",[],"","CG"),
        new("BOX","ArcFormats|GameRes.Formats.Aoi.BoxOpener",Convert.FromHexString("414F4942"),""),
        new("PCARC","ArcFormats|GameRes.Formats.FrontierWorks.PcArcOpener",Convert.FromHexString("30313030"),".pcarc"),
        new("DAT/GDP","ArcFormats|GameRes.Formats.Guyzware.GdpOpener",[],".dat|.gdp"),
        new("NKPACK/NekoNovel","ArcFormats|GameRes.Formats.NekoNovel.NkpackOpener",Convert.FromHexString("0F0000004E4B4E4F45564C205041434B414745"),""),
        new("PidaV1","ArcFormats|GameRes.Formats.CatSystem.PidaOpenerV1",Convert.FromHexString("7323F26D"),""),
        new("DAT/GPDA","ArcFormats|GameRes.Formats.MAGES.GpdaOpener","GPDA"u8.ToArray(),""),
        new("ARC/Princess Soft ARC20","ArcFormats|GameRes.Formats.MAGES.ARC20Opener","ARC "u8.ToArray(),""),
        new("DAT/FARC Rozen Maiden PS3 archive","ArcFormats|GameRes.Formats.MAGES.FARCOpener","FARC"u8.ToArray(),""),
        new("DAT/CASN ShinHayarigami","ArcFormats|GameRes.Formats.NipponIchi.CASNOpener","CASN"u8.ToArray(),""),
        new("DAT/PS_FS ShinHayarigami2","ArcFormats|GameRes.Formats.NipponIchi.PSFSOpener","PS_FS_V1"u8.ToArray(),""),
        new("HFA","ArcFormats|GameRes.Formats.HuneX.HfaOpener","HUNEXGGEFA10"u8.ToArray(),""),
        new("PAC/PS2","ArcFormats|GameRes.Formats.DigitalWorks.PacPS2Opener","PAC\0"u8.ToArray(),".pac"),
        new("LAY/MAGES","ArcFormats|GameRes.Formats.MAGES.LayOpener",[],".lay"),
        new("MZP","ArcFormats|GameRes.Formats.HuneX.MrgOpener","mrgd00"u8.ToArray(),""),
        new("PacV1/Entergram","ArcFormats|GameRes.Formats.Entergram.PacOpenerV1","PAC VER-1.00\0\0\0\0"u8.ToArray(),""),
        new("BIN/LoveOnce","ArcFormats|GameRes.Formats.MAGES.LoveOnceOpener",[],".bin","data.bin"),
        new("GTF/Rozen Maiden PS3 Image archive","ArcFormats|GameRes.Formats.MAGES.GTFOpener",[0x02,0x02,0,0xff],""),
        new("P2T","ArcFormats|GameRes.Formats.KID.P2tOpener",[],".p2t"),
        new("PAC/LZS-TIM2","ArcFormats|GameRes.Formats.DigitalWorks.PacSingleOpener","LZS\0"u8.ToArray(),".pac"),
        new(KidSectorArchive,"ArcFormats|GameRes.Formats.Kid.DATRAWOpener",[],".dat"),
        new("KLZ/KID PS2","ArcFormats|GameRes.Formats.Kid.KlzOpener",[],".klz"),
        new("DAT/LNK","ArcFormats|GameRes.Formats.Kid.LnkOpener","LNK\0"u8.ToArray(),""),
        new(ScxaArchive,"ArcFormats|GameRes.Formats.FC01.SCXAOpener","SCXA"u8.ToArray(),""),
        new("DAT/PENGUIN","ArcLegacy|GameRes.Formats.PenguinWorks.DatOpener",[],".dat"),
        new(KbmArchive,"ArcLegacy|GameRes.Formats.Ruri.KbmOpener","KBM"u8.ToArray(),".kbm"),
        new("PAK/DATATOP","ArcFormats|GameRes.Formats.Moonstone.MtsPakOpener","DATA$TOP"u8.ToArray(),""),
        new(EdoireArchive,"ArcFormats|GameRes.Formats.Edoire.ArcOpener","@ARCH000"u8.ToArray(),".arc"),
        new("DAT/DUKE","ArcLegacy|GameRes.Formats.Duke.DatOpener",[],".dat"),
        new("DAT/FOG","ArcFormats|GameRes.Formats.Fog.DatOpener",[],".dat"),
        new("BinV1/CSPACK","ArcFormats|GameRes.Formats.CatSystem.BinOpenerV1","aDg@"u8.ToArray(),""),
        new("ZT/PACK","ArcFormats|GameRes.Formats.CatSystem.ZtOpener",[],".zt"),
        new("DAT/IRIS","ArcExtra|GameRes.Formats.CatSystem.IrisPckOpener","IRISPCK"u8.ToArray(),""),
        new("DAT/TIMELEAP","ArcFormats|GameRes.Formats.FrontWing.DatOpener",[],".dat"),
        new("PAC/TLP","ArcFormats|GameRes.Formats.FrontWing.TlpOpener","TLP_DAT"u8.ToArray(),""),
        new("DAT/DISCOVERY","ArcLegacy|GameRes.Formats.Discovery.DatOpener",[],".dat"),
        new("MPK/KURUMI","ArcLegacy|GameRes.Formats.Kurumi.MpkOpener","MP"u8.ToArray(),""),
        new("PACK/LUNE","ArcLegacy|GameRes.Formats.Lune.PackOpener",[],".dat|.wda|.bgm"),
        new("DAT/PIAS","ArcLegacy|GameRes.Formats.Pias.DatOpener",[],".dat"),
        new("DAT/PIAS/ENC","ArcLegacy|GameRes.Formats.Pias.EncryptedDatOpener",[],".dat"),
        new("P00","ArcLegacy|GameRes.Formats.Broccoli.P00Opener",[],".p00|.pak"),
        new("PAK/BROCCOLI","ArcLegacy|GameRes.Formats.Broccoli.PakOpener",[],".pak"),
        new("FPD","ArcFormats|GameRes.Formats.Anchor.FpdOpener","FPD\0"u8.ToArray(),""),
        new("DAT/PUREMAIL","ArcFormats|GameRes.Formats.GameSystem.PmDatOpener",[],".dat"),
        new("PD/KAAS","ArcFormats|GameRes.Formats.KAAS.PdOpener",[],".pd"),
        new("GAL/X","ArcFormats|GameRes.Formats.LiveMaker.GalXOpener","GaleX200"u8.ToArray(),""),
        new("DAT/vf","ArcFormats|GameRes.Formats.LiveMaker.VffOpener",[],".dat|.exe"),
        new("EXE","ArcExtra|GameRes.Formats.Microsoft.ExeOpener","MZ"u8.ToArray(),".exe"),
        new("EXE/NE","ArcExtra|GameRes.Formats.Microsoft.NeExeOpener","MZ"u8.ToArray(),".exe"),
        new("KOTORI/Xuse","ArcFormats|GameRes.Formats.Xuse.KotoriOpener","KOTORI"u8.ToArray(),".bin"),
        new("WAG","ArcFormats|GameRes.Formats.Xuse.WagOpener",[],".wag|.4ag|.004"),
        new("KOE","ArcFormats|GameRes.Formats.RealLive.KoeOpener","KOEPAC\0"u8.ToArray(),".koe"),
        new("ARC/RPM","ArcFormats|GameRes.Formats.Rpm.ArcOpener",[],".arc"),
        new("VIDEO/LEAF","ArcFormats|GameRes.Formats.Leaf.VideoOpener",[],".video"),
        new("EPK/Ellefin","ArcFormats|GameRes.Formats.Ellefin.EpkOpener","EPK"u8.ToArray(),""),
        new("PAK/vav","ArcFormats|GameRes.Formats.FrontWing.PakOpener","vav\0"u8.ToArray(),""),
        new("CMB","ArcLegacy|GameRes.Formats.PineSoft.CmbOpener",[],".cmb"),
        new("YSK","ArcLegacy|GameRes.Formats.GPlay.YskOpener","AA"u8.ToArray(),""),
        new("KCAP","ArcFormats|GameRes.Formats.Selene.PackOpener","KCAP"u8.ToArray(),".pack"),
        new("SDAT","ArcFormats|GameRes.Formats.Leaf.SDatOpener","Filename    "u8.ToArray(),""),
        new("PACK/EXFS","ArcFormats|GameRes.Formats.NEKOWORKs.NekoWorksPackOpener","EXFS"u8.ToArray(),""),
        new("PL00/KAGUYA","ArcFormats|GameRes.Formats.Kaguya.PL00Opener","PL00"u8.ToArray(),".plt"),
        new("ARC/AF01","ArcFormats|GameRes.Formats.Kaguya.AfOpener","AF01"u8.ToArray(),""),
        new("GAR/SAS5","ArcFormats|GameRes.Formats.Sas5.GarOpener","GAR "u8.ToArray(),".gar"),
        new("SEP5","ArcFormats|GameRes.Formats.Sas5.Sep5Opener","SEP5"u8.ToArray(),""),
        new("MIP","ArcFormats|GameRes.Formats.Musica.MipOpener",[],".mip"),
        new("PL10/KAGUYA","ArcFormats|GameRes.Formats.Kaguya.PL10Opener","PL10"u8.ToArray(),".plt"),
        new("CHR/Palette","ArcFormats|GameRes.Formats.Palette.ChrOpener","char"u8.ToArray(),".chr"),
        new("CG/PARSLEY/1","ArcFormats|GameRes.Formats.Parsley.CgV1Opener",[],""),
        new("G2","ArcFormats|GameRes.Formats.Glib2.G2Opener",Convert.FromHexString("1033D347"),".g2|.stx"),
        new("DAT/HED","ArcFormats|GameRes.Formats.Origin.HedDatOpener",[],".dat"),
        new("EME","ArcFormats|GameRes.Formats.EmonEngine.EmeOpener","RREDATA "u8.ToArray(),".eme|.rre"),
        new("NPA-SG","ArcFormats|GameRes.Formats.NitroPlus.NpaSteinsGateOpener",[],".npa"),
        new("NPA","ArcFormats|GameRes.Formats.NitroPlus.NpaOpener",Convert.FromHexString("4E504101"),".npa"),
        new("NPK","ArcFormats|GameRes.Formats.NitroPlus.NpkOpener","NPK"u8.ToArray(),".npk"),
        new("DAT/RepiPack","ArcFormats|GameRes.Formats.Littlewitch.DatOpener","RepiPack"u8.ToArray(),""),
        new("NOA","ArcFormats|GameRes.Formats.Entis.NoaOpener",[],".noa|.dat|.rsa|.arc|.emc"),
        new("SXSTORAGE","ArcExtra|GameRes.Formats.Sakana.SxOpener",[],".sx"),
        new("DAT/IGS","ArcExtra|GameRes.Formats.CellWorks.IgsDatOpener",[],".dat"),
        new("ERI/MULTI","ArcFormats|GameRes.Formats.Entis.EriOpener","Enti"u8.ToArray(),".eri"),
        new("ANI","ArcFormats|GameRes.Formats.Ags.AniOpener",[],".ani"),
        new(TlgQoiArchiveKey,"ArcFormats|GameRes.Formats.KiriKiri.TlgOpener","TLGqoi\0raw\x1a"u8.ToArray(),".tlg"),
        new("DAT/NEKOPACK","ArcFormats|GameRes.Formats.Neko.DatOpener","NEKOPACK"u8.ToArray(),".dat"),
        new("NEKOPACK/1","ArcFormats|GameRes.Formats.Neko.Pak1Opener","NEKOPACK"u8.ToArray(),".dat"),
        new("NEKOPACK/2","ArcFormats|GameRes.Formats.Neko.Pak2Opener","NEKOPACK"u8.ToArray(),".dat"),
        new("PAZ","ArcFormats|GameRes.Formats.Musica.PazOpener",[],".paz|.dat"),
        new("ASD/SPIEL","ArcLegacy|GameRes.Formats.KApp.AsdAudioOpener",[],".asd"),
        new("ASD/KTOOL","ArcLegacy|GameRes.Formats.KApp.AsdKToolOpener","ktool210"u8.ToArray(),".asd"),
        new("FPK/MOONHIR","ArcFormats|GameRes.Formats.MoonhirGames.FpkOpener",Convert.FromHexString("46504B0030313030"),".fpk"),
        new("CPZ","ArcFormats|GameRes.Formats.Purple.CpzOpener","CPZ"u8.ToArray(),".cpz"),
        new(HibikiDatArchive,"ArcFormats|GameRes.Formats.YaneSDK.HDatOpener",[],".dat"),
        new("PACK/QLIE","ArcFormats|GameRes.Formats.Qlie.PackOpener",[],".pack"),
        new("CMP","ArcFormats|GameRes.Formats.GameSystem.CmpOpener",[],".cmp"),
    ];
    private static readonly Dictionary<string,Registration> ByKey=Formats.ToDictionary(r=>r.Key);
    private static readonly Encoding Japanese=Encoding.GetEncoding(932,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback);
    private static readonly Encoding Unicode=new UnicodeEncoding(false,false,true);
    private static readonly Encoding Utf8=new UTF8Encoding(false,true);
    internal static IEnumerable<KeyValuePair<string,string>> Readers=>Formats.Select(r=>KeyValuePair.Create(r.Key,r.Owner));
    internal static string? Owner(string key)=>ByKey.GetValueOrDefault(key)?.Owner;
    internal static (string Extensions, string Magic) FormatHints(string key) => ByKey.TryGetValue(key, out var format)
        ? (format.Extension, Convert.ToHexString(format.Signature)) : ("", "");

    internal static bool IsMappedContainer(string key)=> key is "DAT/HED" or KbmArchive or "GAL/X" or "BIN/PAC" or "ARC/FOMA" or "DAT/PCG" or "BIN/HED" or "BDT" or "ALF" or "GRP/EXHIBIT" or "DAT/PAPRIKA" or "CP3/FRAMES" or "CHR/TIGERMAN/FRAMES" or "IAF/MULTI" or "CHR/GAMESYSTEM" or "FG" or "MNG/FRAMES" or "AR2/IDX" or "ABM/FRAMES" or "SPC/CRI" or "S25/RIO" or "TAN/DO" or "MGR/FRAMES";

    internal static IEnumerable<string> CompanionPaths(string path,string key,string? root=null)=>
        key=="MCDAT/LightVN"?LightVnCompanions(path,root):
        key=="MIP" && FindMipProgram(path,root) is {} program?[program]:
        key=="NPA"?NitroNpaCompanions(path):
        key=="NOA"?NoaCompanions(path,root):
        key=="ERI"?EriImageCompanions(path,root):
        key=="PAZ"?PazVolumePaths(path):
        key=="CPZ"?CpzCompanions(path):
        key=="PACK/QLIE"?QliePackCompanions(path,root):
        IsBellBody(key) && BellCompanion(path,key) is {} bell?bell.Metadata==null?[bell.Path]:[bell.Path,bell.Metadata]:
        key=="ALF"?AlfIndexes(path):key=="EPK"?EpkVolumes(path):key=="DAT/MPF2"?ApricotParts(path):
        key=="GPK/STACK" && root!=null?StackKeys(path,root).Select(x=>x.Path):
        key=="DAT/FOG"?FogCompanions(path):
        key=="DAT/vf"?LiveMakerCompanions(path):
        key=="BIN/HED" && root!=null && ElfHedMap(path,root) is {} map && ElfHedIndex(path) is {} index?[index,map]:
        key=="BIN/OZ"?OzListFiles(path):key=="DET"?DetCompanions(path):CompanionPath(path,key) is {} p && (key!="CG/DESERT" || root==null || SafeFiles.Within(p,root))?[p]:[];

    internal static string? CompanionPath(string path,string key)
    {
        string folder=Path.GetDirectoryName(path)!;
        string filename=Path.GetFileNameWithoutExtension(path);
        return key switch {
            "SXSTORAGE"=>SakanaCompanion(path),
            "LAY/MAGES"=>ConsoleAtlasPath(path),
            "BIN/LoveOnce"=>ConsoleLoveOnceIndex(path),
            "DAT/PIAS" or "DAT/PIAS/ENC"=>PiasTextPath(path),
            "P00"=>BroccoliIndex(path),
            "DAT/PACK"=>Path.Combine(folder,"index.idx"),
            "DAT/MIRIS"=>Path.Combine(folder,filename+"l.dat"),
            "DAT/PAC" when int.TryParse(filename,out int number) && number>0=>Path.Combine(folder,(number-1).ToString("D3",System.Globalization.CultureInfo.InvariantCulture)+".dat"),
            "SPD/SLG"=>Path.ChangeExtension(path,".spl"),
            "GD/Xuse"=>Path.ChangeExtension(path,".dll"),
            "BCD"=>Path.ChangeExtension(path,".bcl"),
            "DSK/PFT"=>Path.ChangeExtension(path,".pft"),
            "GPC"=>Path.ChangeExtension(path,".gph"),
            "SNR" or "SND"=>Path.ChangeExtension(path,".snh"),
            "BIN/ARC1" or "FFA/DAT"=>Path.ChangeExtension(path,".lst"),
            "AR2/IDX" or "LB5"=>Path.ChangeExtension(path,".idx"),
            "PAC/HED" or "DAT/HED"=>Path.ChangeExtension(path,".hed"),
            "LIB/SYSTEM98"=>Path.ChangeExtension(path,".cat"),
            "DATA/UCOM"=>Path.Combine(folder,"data01"),
            "ARC/LSD"=>Path.ChangeExtension(path,".bin"),
            "DAT/LAZYCREW"=>LazyIndexPath(path),
            "WBM/HYPATIA"=>LegacyPictures.HypatiaPalettePath(folder),
            "LSG"=>LegacyPictures.LsgPalettePath(folder,Path.GetFileName(path)),
            "CBM"=>LegacyPictures.CbmPalettePath(folder,Path.GetFileName(path)),
            "FG/FWEI"=>Path.ChangeExtension(path,".fge"),
            "BYTES/UNITY"=>UnityLinkerCompanion(path),
            "BIN/IDX"=>Path.ChangeExtension(path,".idx"),
            "ARC/AZ/encrypted"=>AzSystemCompanion(path),
            "DATA/Csystem"=>CsystemDataCompanion(path),
            "PAK/EAGLS"=>EaglsArchiveIndex(path),
            "SERAPH/ARCH"=>SeraphArchiveIndex(path),
            "DAT/JAM"=>JamCompanion(path),
            "DAT/PCG"=>GrooverIndexPath(path),
            "BIN/HED"=>ElfHedIndex(path),
            "BDT" when !filename.Equals("dt004",StringComparison.OrdinalIgnoreCase) &&
                filename.StartsWith("dt0",StringComparison.OrdinalIgnoreCase)=>BdtMaster(path),
            "ARC/ARI"=>Path.ChangeExtension(path,".ari"),
            "ALF"=>AlfIndexes(path).FirstOrDefault(),
            "GRP/EXHIBIT"=>ExhibitIndex(path)?.Path,
            "DAT/PAPRIKA"=>Path.Combine(folder,"SCNPK.DAT"),
            "BND/IDX" or "PAC/IDX"=>Path.ChangeExtension(path,".idx"),
            "QPK"=>Path.ChangeExtension(path,".qpi"),
            "MPK/HG"=>Path.Combine(folder,"00.mpk"),
            "CG/DESERT"=>DesertProgram(path),
            "X/RARE"=>Path.Combine(folder,"seisen.exe"),
            "DAT/CPN"=>Path.ChangeExtension(path,".cpn"),
            "ARC/Tactics/0"=>path+".dll",
            _=>null
        };
    }


    internal static string[] Candidates(ReadOnlySpan<byte> header,ScanFile file)
    {
        if(header.Length<8)return file.Extension==".dat" && LiveMakerVolumeCandidate(file,header)?["DAT/vf"]:[];
        var matches=new List<string>();
        foreach(var f in Formats){
            if (f.Key == UnityGame.Bundle)
            {
                if (HasUnityFsSignature(header, out _)) matches.Add(f.Key);
                continue;
            }
            if(f.Key=="TCD" && !TopCatStamp(header))continue;
            if(f.Key==HibikiDatArchive && (file.Extension!=".dat" || !LooksLikeHibikiDat(header,file.Length)))continue;
            if(f.Key=="DAT/MK2" && !MaikaMk2Stamp(header))continue;
            if(f.Key=="A5R")
            {
                if(file.Extension is ".a5r" or ".a5e" && PinkyStamp(header))matches.Add(f.Key);
                continue;
            }
            if(f.Key=="PKK")
            {
                if(U32(header) is 0x695ecd6e or 0x695ecd6f && (file.Extension is ".pkk" or ".skn"))matches.Add(f.Key);
                continue;
            }
            if(!header.StartsWith(f.Signature) || f.Extension.Length>0 &&
                !f.Extension.Split('|').Contains(file.Extension) ||
                f.Name!=null && !f.Name.Equals(file.Name,StringComparison.OrdinalIgnoreCase))continue;
            if(f.Key=="ALL/GIGA" && !Giga273Layouts.Value.ContainsKey(file.Name))continue;
            if(f.Key=="LIBP" && !IsMalieLibpCandidate(header))continue;
            if(IsAzArchive(f.Key) && !AzArchiveCandidate(header,file.Length,f.Key))continue;
            if(f.Key=="DATA/Csystem" && CsystemDataCompanion(file.Path)==null)continue;
            if(IsDxLibArchive(f.Key) && !DxLibCandidate(header,file.Length,f.Key))continue;
            if(f.Key=="PAK/EAGLS" && EaglsArchiveIndex(file.Path)==null)continue;
            if(f.Key=="DAT/GX4LIB" && !Gx4ArchiveCandidate(header,file.Length))continue;
            if(f.Key=="GRP/ICE" && !IceArchiveCandidate(header,file.Length))continue;
            if(f.Key=="SERAPH/ARCH" && !File.Exists(SeraphArchiveIndex(file.Path)))continue;
            if(f.Key=="MCDAT/LightVN" && LightVnArchiveRoot(file.Path)==null)continue;
            if(f.Key=="EVB" && !(At(header,"EVB\0"u8) || At(header,"MZ"u8)))continue;
            if(f.Key=="DXR" && !(IsDirectorStamp(header) || file.Extension==".exe" && At(header,"MZ"u8)))continue;
            if(f.Key=="SWF" && !IsSwfStamp(header))continue;
            if(f.Key is "MRG/FC01" or "MRG/2" && (header.Length<16 || (U16(header[6..])>=2)!=(f.Key=="MRG/2")))continue;
            if(f.Key=="BDF" && !BdfHeader(header,file.Length))continue;
            if(f.Key=="LST" && NextonListFile(file.Path)==null)continue;
            if(f.Key=="FLT" && !At(header,"LIB_PACKDATA0000"u8))continue;
            if(f.Key=="DAT/Ail" && (U32(header) is 0 or >200000 || 4+4L*U32(header)>=file.Length))continue;
            if(f.Key=="SAF" && !SafHeader(header,file.Length))continue;
            if(f.Key=="PMA" && (header[0]^0x21)!=0x78)continue;
            if(f.Key=="BIN/ABEL" && U32(header)!=file.Length)continue;
            if(f.Key=="DAT/NNNN" && file.Extension!=".dat")continue;
            if(f.Key=="SDA/MMFASS" && (U32(header[4..])<36 || U32(header[4..])>=file.Length))continue;
            if(f.Key=="ARC/ADVSYS3" && !file.Name.StartsWith("arc",StringComparison.OrdinalIgnoreCase))continue;
            if(f.Key=="SUD" && U32(header)!=0 && !At(header[4..],"OggS"u8))continue;
            if(f.Key=="DAT/W/VOICE" && (U32(header)==0 || U32(header)>200000 || 8+4L*U32(header)>U32(header[4..])))continue;
            if(f.Key=="FFA/JDAT" && (U32(header)<4 || U32(header)>=file.Length || (file.Length-U32(header))%52!=0))continue;
            if(f.Key=="DAT/PACK" && !File.Exists(Path.Combine(file.Directory,"index.idx")))continue;
            if(f.Key=="DAT/MIRIS" && !File.Exists(Path.Combine(file.Directory,Path.GetFileNameWithoutExtension(file.Name)+"l.dat")))continue;
            if(f.Key is "BND/IDX" or "PAC/IDX" && !File.Exists(Path.ChangeExtension(file.Path,".idx")))continue;
            if(f.Key=="DAT/BR" && (header.Length<20 || U32(header[8..]) is 0 or >200000 || U32(header[12..])<16+4L*U32(header[8..])))continue;
            if(f.Key=="PAK/ScrPlayer" && header[3] is not ((byte)'k') and not ((byte)'2'))continue;

            if(f.Key=="VFS/AOI" && !(At(header,"VF"u8)||At(header,"VL"u8)))continue;
            if(f.Key=="HIM5" && !(At(header,"Him5"u8)||At(header,"SHS7"u8)))continue;
            if(f.Key=="PAK/SYSTEM21" && U32(header) is not 0x798af589 and not 0x978fad8f)continue;
            if(f.Key=="DAT/EGO/1" && (U32(header)<17 || U32(header)+4L>=file.Length || U32(header[4..]) is <=16 or >256))continue;
            if(f.Key is "DSK/PFT" or "GPC" or "SNR" && !File.Exists(CompanionPath(file.Path,f.Key)))continue;
            if(f.Key=="AOS" && header[0]==0 || f.Key=="AOSv2" && U32(header)!=0)continue;
            if(f.Key=="BIN/Dogenzaka/2" && (U32(header) is <2 or >200000 || U32(header[4..])!=0))continue;
            if(f.Key=="A98" && (U16(header)<2 || U16(header)!=0x4000 && 2L+16L*U16(header)>=file.Length))continue;
            if(f.Key=="AVC" && (file.Length<128 || !PossibleAvc(header)))continue;
            if(f.Key=="AFA" && (header.Length<16 || !At(header[8..],"AlicArch"u8)))continue;
            if(f.Key=="DAT/CIRCUS" && (U32(header) is <2 or >200000 || 4L+40L*U32(header)>=file.Length || header[4]<32))continue;
            if(f.Key=="DAT/AI5WIN" && (U32(header)^U32(header[4..])) is <1 or >200000)continue;
            if(f.Key=="SERAPH/VOICE" && !SeraphVoiceName.IsMatch(file.Name))continue;
            if(f.Key=="PX/LEAF" && (header.Length<24 || U16(header[16..])!=0x80 || !At(header[20..],"Leaf"u8)))continue;
            if(f.Key=="CMB/VOICE" && (header.Length<40 || U32(header[36..]) is 0 or >200000 || U32(header)!=44L+4L*U32(header[36..])))continue;
            if(f.Key=="UCA" && (U32(header[4..]) is 0 or >200000 || 16+16L*U32(header[4..])>=file.Length))continue;
            if(f.Key=="UWF" && file.Length<=0x1500)continue;
            if(f.Key=="USF" && (header.Length<16 || U32(header[12..])==0 || U32(header[12..])>=file.Length || (U32(header[12..])&15)!=0))continue;
            if(f.Key=="DAT/PAPRIKA" && (file.Name.Length<10 || !PaprikaNames.Any(x=>file.Name.StartsWith(x,StringComparison.OrdinalIgnoreCase))))continue;
            if(f.Key=="GRP/EXHIBIT" && (At(header,"AiFS"u8) || !ExhibitName.IsMatch(file.Name)))continue;
            if(f.Key is "ALF" or "GRP/EXHIBIT" or "DAT/PAPRIKA" && !File.Exists(CompanionPath(file.Path,f.Key)))continue;
            if(f.Key=="PAC/SOFTPAL" && (U32(header) is 0 or >200000 || 0x3fe+24L*U32(header)>=file.Length))continue;
            if(f.Key==Hg2Image.ArchiveKey && !Hg2Image.IsFrameSet(header))continue;
            if(f.Key=="PAC/HED" && !File.Exists(CompanionPath(file.Path,f.Key)))continue;
            if(f.Key=="PAK/NITRO+" && (U32(header) is not (2 or 3) || file.Length<277))continue;
            if(f.Key=="ARC/Will" && (U32(header) is 0 or >255 || header[4]<32))continue;
            if(f.Key=="ARC/WillV2" && (U32(header) is 0 or >200000 || U32(header[4..])<10L*U32(header) || 8L+U32(header[4..])>=file.Length))continue;
            if(f.Key=="PAC/ADS" && (U32(header)<272 || U32(header)>=file.Length || U32(header[4..])>512))continue;
            if(f.Key=="PK/BANANA" && (U32(header) is 0 or >200000 || 10L*U32(header)>=file.Length || header[4]==0))continue;
            if(f.Key=="PAK/CHERRY" && (U32(header) is 0 or >200000 || 8L+24L*U32(header)!=U32(header[4..]) || U32(header[4..])>=file.Length))continue;
            if(f.Key is "C24/FRAMES" or "C25/FRAMES" && U32(header[4..]) is <2 or >200000)continue;
            if(f.Key=="PACK/FACTOR" && !FactorName(file.Name))continue;
            if(f.Key=="AST" && header[3] is not ((byte)'1') and not ((byte)'2'))continue;
            if(f.Key=="GsPack" && !At(header,"DataPack5"u8) && !At(header,"GsPack5"u8) && !At(header,"GsPack4"u8))continue;
            if(f.Key=="LIB/SYSTEM98" && !File.Exists(CompanionPath(file.Path,f.Key)))continue;
            if(f.Key=="ARC/AI6WIN" && (U32(header) is 0 or >200000 || 4+272L*U32(header)>=file.Length || header[4]==0))continue;
            if(f.Key=="PAK/ABOGADO" && (U16(header)==0 || U16(header[2..])>1 || 4+72L*U16(header)>=file.Length || header[4]<32))continue;
            if(f.Key=="BIN/Dogenzaka" && (U32(header) is 0 or >200000 || 4+8L*U32(header)>U32(header[4..]) || U32(header[4..])>=file.Length))continue;
            if(f.Key=="NFS" && (header.Length<32 || U32(header) is 0 or >200000 ||
                U32(header[28..])!=(uint)header[0]*0x01010101u || 4+32L*U32(header)>=file.Length))continue;
            if(f.Key=="PAC/PENGUIN" && PenguinFileSuffix(Path.GetFileNameWithoutExtension(file.Name))==null)continue;
            if(f.Key=="PAK/SP" && U32(header) is not (0x69695669 or 0x8492e36f))continue;
            if(f.Key=="DAT/BK" && (U32(header)<8 || (long)U32(header)+U32(header[4..])!=file.Length))continue;
            if(f.Key=="ARC/LIBIDO" && (header.Length<36 || U32(header) is 0 or >200000 ||
                U32(header[32..])<4+32L*U32(header) || U32(header[32..])>=file.Length))continue;
            if(f.Key=="BIN/EBG_SYSTEM" && file.Length%EbgImageBytes!=0)continue;

            if(f.Key=="DNS" && (header.Length<16 || !file.Name.EndsWith("data.dns",StringComparison.OrdinalIgnoreCase) || U32(header[8..])!=0x8000))continue;
            if(f.Key=="DET" && (!File.Exists(Path.ChangeExtension(file.Path,".nme")) || DetTablePath(file.Path)==null))continue;
            if(f.Key=="ARK" && (U32(header) is 0 or >200000 || 4+268L*U32(header)>=file.Length))continue;
            if(f.Key=="DAT/YOUKAI/1" && (U32(header) is 0 or >200000 || U32(header[4..])!=0 ||
                32L+272L*U32(header)>=file.Length))continue;
            if(f.Key=="PD/3" && (header.Length<16 || U32(header) is 0 or >200000 || U32(header[4..])==0 ||
                24L+284L*U32(header)+U32(header[12..])!=file.Length))continue;
            if(f.Key=="WVB" && (U32(header[4..])<=8 || (U32(header[4..])&7)!=1 || U32(header[4..])>=file.Length))continue;
            if(f.Key=="GRP/MINK" && (file.Extension.Length!=0 || U32(header) is 0 or >200000 ||
                U32(header[4..])<8 || U32(header[4..])+32L*U32(header)>file.Length))continue;
            if(f.Key=="WSM2" && header[3] is not ((byte)'2') and not ((byte)'3'))continue;
            if(f.Key=="DAT/AIR" && (file.Length>0x40000000 || file.Length-BinaryPrimitives.ReadUInt32BigEndian(header) is <=0 or >0x100000))continue;
            if(f.Key=="CP3/FRAMES" && (header.Length<60 || U32(header[8..])<2))continue;
            if(f.Key=="MBF" && header[3] is not ((byte)'0') and not ((byte)'1'))continue;

            if(f.Key=="PAK/MAGI" && (header.Length<16 || U32(header) is not (3 or 4) || U32(header[4..]) is 0 or >200000 ||
                U32(header[12..])<2 || 0x118L+U32(header[12..])>=file.Length))continue;
            if(f.Key=="DAT/LAZYCREW" && LazyVolumeId(file.Name)==0)continue;
            if(f.Key=="DAT/ACTGS" && (header.Length<48 || U32(header) is 0 or >200000 ||
                U32(header[4..])!=0 || U32(header[8..])!=0 || U32(header[12..])!=0 || 16L+32L*U32(header)>=file.Length))continue;
            if(f.Key=="CG/ACTGS" && (header.Length<48 || !HasActressHeader(header[4..12])))continue;
            if(f.Key=="CG/ACTGS/2" && (file.Length<=0x1020 || U32(header) is 0 or >200000))continue;

            if(f.Key=="PD" && !(At(header[4..],"Only"u8) || At(header[4..],"Plus"u8)))continue;
            if(f.Key=="DATA/UCOM" && !File.Exists(Path.Combine(file.Directory,"data01")))continue;
            if(f.Key=="ARC/LSD" && !File.Exists(Path.ChangeExtension(file.Path,".bin")))continue;
            if(f.Key=="PAC/TMR-HIRO")
            {
                long count=U16(header),name=header[2],at=U32(header[3..]);
                if(count==0 || name==0 || at>=file.Length || at!=7+(name+8)*count && at!=7+(name+12)*count)continue;
            }
            if(f.Key=="SDT/UMA" && U32(header)>1)continue;
            if(f.Key=="PK/B-ROOM/E" && (U32(header)^0xff559977u) is 0 or >200000)continue;
            if(f.Key=="DAT/0verflow" && (file.Length<=1536 || 512L*U32(header) is <1536 || 512L*U32(header)>=file.Length))continue;
            if(f.Key=="DAT/UNKNOWN" && (header.Length<12 || U32(header) is 0 or >200000 || U32(header[4..]) is <12 or >16 ||
                U32(header[8..])!=12+U32(header)*U32(header[4..])))continue;
            if(f.Key=="ARC/AI5WIN" && !Ai5ArchiveCandidate(header,file.Length))continue;
            if(f.Key=="FLAT" && !At(header,"FLAT"u8) && !At(header,"ELNA"u8))continue;
            if(f.Key=="NEKO/SPR" && !File.Exists(Path.Combine(file.Directory,"app.info")))continue;
            if(f.Key=="TAD" && !TadHeader(header))continue;
            if(f.Key=="MGPK" && U32(header[4..])==0)continue;
            if(f.Key=="BIN/OZ" && file.Name.Equals("lists.bin",StringComparison.OrdinalIgnoreCase) &&
                File.Exists(Path.ChangeExtension(file.Path,".lst")))continue;
            if(f.Key=="YK/KOEI" && !KoeiYkCandidate(file.Name,file.Length))continue;
            if(f.Key=="DAT/WEAPON" && !WeaponDatCandidate(file.Name,file.Length))continue;
            if(f.Key=="BIN/UME" && !UmeSectorHeader(header,file.Length))continue;
            if(f.Key=="ARC/FOMA" && !FomaInitialPayload(header))continue;
            if(f.Key=="BIN/ACPXPK" && !FavoriteAcpHeader(header))continue;
            if(f.Key=="DAT/PCG" && GrooverIndexPath(file.Path)==null)continue;
            if(f.Key=="BIN/HED" && (!ElfHedName(Path.GetFileNameWithoutExtension(file.Name)) ||
                ElfHedIndex(file.Path)==null))continue;
            if(f.Key=="BIN/RAIN" && !RainFileName(file))continue;
            if(f.Key=="DAT/JAM" && (file.Name.Equals("00000000.dat",StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(JamCompanion(file.Path))))continue;
            if(f.Key=="BIN/IDX" && !File.Exists(CompanionPath(file.Path,f.Key)))continue;
            if(f.Key=="ASSETS/UNITY" && !UnityAssetsHeader(header,file.Length))continue;
            if(f.Key=="BYTES/UNITY" && UnityLinkerCompanion(file.Path)==null)continue;
            if(f.Key=="PAC/NEXAS" && (header.Length<12 || header[3]=='K' || U32(header[4..]) is 0 or >200000 ||
                U32(header[8..])>4))continue;
            if(f.Key=="DPM" && (header.Length<16 || U32(header[8..]) is 0 or >200000))continue;
            if(f.Key=="BDT" && !(At(header,"OggS"u8) || header.Length>=12 && At(header,"RIFF"u8) && At(header[8..],"AVI "u8) ||
                file.Name.StartsWith("dt0",StringComparison.OrdinalIgnoreCase) && PackedAgsiHeader(header,file.Length)))continue;
            if(f.Key=="PAK/AGSI" && !PackedAgsiHeader(header,file.Length) &&
                (file.Extension!=".pak" && U32(header)!=0x24a02028 || !AgsiProtectedHeader(file.Path,header,file.Length)))continue;
            if(f.Key=="NPF" && (header.Length<32 || U32(header[4..])!=4 || U32(header[8..])!=1))continue;
            if(f.Key=="GPK/STACK" && !HasStackTail(file.Path,file.Length))continue;
            if(f.Key=="ADS" && file.Length<56)continue;
            if(f.Key=="ARC/REC" && (header.Length<16 || U32(header) is <16 or >512 || U32(header[8..]) is 0 or >200000 ||
                U32(header[4..])<U32(header[8..]) || 16+(U32(header[4..])+2L)*U32(header)>=file.Length))continue;

            if(f.Key=="PK/IVORY" && header[3] is not ((byte)' ') and not ((byte)'2'))continue;
            if(f.Key=="IAF/MULTI" && (file.Length<64 || U32(header[1..])+25L>=file.Length))continue;
            if(f.Key=="CHR/TIGERMAN/FRAMES" && (U32(header)<48 || U32(header[4..])<16 ||
                U32(header)+U32(header[4..])+16L>file.Length))continue;
            if(f.Key is "SND" or "BIN/ARC1" && !File.Exists(CompanionPath(file.Path,f.Key)))continue;
            if(f.Key=="DAT/SAKURA" && (header.Length<=32 || header[32]==0 || U32(header)==0 ||
                32+272L*U32(header)>=file.Length))continue;
            if(f.Key=="BIN/MUGI" && (file.Length<=0xc000 || header[0]==0))continue;
            if(f.Key=="DAT/NekoSDK" && (file.Length<=280 || header[0]==0))continue;
            if(f.Key=="DAT/YaneSDK")
            {
                int count=U16(header)^0x8080;
                if(count is <=0 or >short.MaxValue || header[2] is 0 or 128 || 2+44L*count>=file.Length)continue;
            }
            if(f.Key=="PAC/MyAdv" && (header.Length<17 || U32(header)==0 || U32(header[4..]) is 0 or >256 ||
                U32(header[8..])<U32(header[4..]) || U32(header[8..])>256 || U32(header[12..]) is 0 or >256 ||
                header[16]!=0x78))continue;
            if(f.Key=="NCL/URAN" && (U32(header)==0 || U32(header)>=file.Length || U16(header[8..]) is 0 or >256))continue;
            if(f.Key=="SPC/CRI" && U32(header) is <=32 or >0x5000000)continue;
            if(f.Key=="WIP/MULTI" && U16(header[4..])<2)continue;
            if(f.Key=="CHR/GAMESYSTEM" && (header.Length<32 || U32(header)!=file.Length ||
                U32(header[4..])<=32 || U32(header[4..])+20L>file.Length))continue;
            if(f.Key=="ABMP/QLIE" && (header[5] is <(byte)'0' or >(byte)'2' || header[6]!=0))continue;
            if(f.Key=="DM" && (U32(header)==0 || 4+44L*U32(header)>=file.Length || header[4]==0))continue;
            if(f.Key=="PAC/TERIOS" && (file.Length<=0x40000 || header[0]<=32))continue;
            if(f.Key=="AR2/NEON" && (header.Length<16 || U32(header)!=U32(header[4..]) ||
                U32(header[8..])!=Ar2WordMask || (U32(header[12..])^Ar2WordMask)>256))continue;
            if(f.Key=="AR2/IDX" && !File.Exists(CompanionPath(file.Path,f.Key)))continue;
            if(f.Key=="PCD/NEJII" && (header.Length<36 || U16(header[16..])!=1 || U16(header[18..]) is <1 or >2))continue;
            if(f.Key=="PAK/MINA/BMP" && !MinaNamePrefix(header,false) ||
                f.Key=="PAK/MINA/WAV" && !MinaNamePrefix(header,true))continue;
            if(f.Key=="LB5" && !File.Exists(CompanionPath(file.Path,f.Key)))continue;
            if(f.Key is "QPK" or "DAT/CPN" or "ARC/Tactics/0" && !File.Exists(CompanionPath(file.Path,f.Key)))continue;
            if(f.Key=="BND" && (U32(header)==0 || U32(header[4..])!=4+12L*U32(header)))continue;
            if(f.Key=="DAT/electr" && (header.Length<48 || U32(header)==0 || 4+44L*U32(header)>U32(header[40..])))continue;
            if(f.Key=="MPK/HG" && header[3] is not ((byte)'P' or (byte)'W'))continue;
            if(f.Key=="IPQ" && !header[8..].StartsWith("IPQ fmt "u8))continue;
            if(f.Key=="TAN/DO" && (file.Length<1041 || U16(header) is 0 or >32767))continue;
            if(f.Key=="S25/RIO" && U32(header[4..])<=1)continue;
            if(f.Key=="MGR/FRAMES" && (U16(header)<=1 || U16(header)>=256 || U32(header[2..])!=2+4*U16(header)))continue;
            if(IsNonColor(f.Key))
            {
                long count=NonColorCount(header,f.Key);
                int rowSize=f.Key=="DAT/MINATO"?17:21;
                if(count is <=0 or >200000 || 8+rowSize*count>file.Length)continue;
            }
            if(IsBellBody(f.Key) && BellCompanion(file.Path,f.Key)==null)continue;
            if(f.Key=="DAT/GDP" && (U32(header) is <1 or >200000 || 4+10L*U32(header)>file.Length))continue;
            if(f.Key=="EPK/Ellefin" && (header[3]&2)==0)continue;
            if(f.Key=="CMB" && PineSoftCmbLayout(Path.GetFileNameWithoutExtension(file.Name),file.Length)==null)continue;
            if(f.Key is "LAY/MAGES" or "BIN/LoveOnce" or "P2T" && !ExtendedConsoleCandidate(header,file,f.Key))continue;
            if(f.Key is KidSectorArchive or "KLZ/KID PS2" && !ConsolePs2Candidate(header,file,f.Key))continue;
            if(IsClassicDirectoryArchive(f.Key) && !ClassicDirectoryCandidate(header,file,f.Key))continue;
            if(f.Key is "ZT/PACK" or "DAT/TIMELEAP" && !CatAndFrontWingCandidate(header,file,f.Key))continue;
            if(IsDiscoveryLunePiasArchive(f.Key) && !DiscoveryLunePiasCandidate(header,file,f.Key))continue;
            if(IsBroccoliAnchorArchive(f.Key) && !BroccoliAnchorCandidate(header,file,f.Key))continue;
            if(f.Key=="DAT/vf" && !LiveMakerVolumeCandidate(file,header))continue;
            if(IsWindowsResourceArchive(f.Key) && !WindowsResourceCandidate(file,header,f.Key))continue;
            if(IsXuseMediaArchive(f.Key) && !XuseMediaCandidate(header,file.Length,f.Key))continue;
            if(f.Key=="YSK" && !HasGPlayVersion(header))continue;
            if(f.Key=="MIP" && !file.Name.Equals("res.mip",StringComparison.OrdinalIgnoreCase) &&
                !file.Name.Equals("sc.mip",StringComparison.OrdinalIgnoreCase))continue;
            if(f.Key=="PL10/KAGUYA" && !UsesFirstFrameCanvas(header))continue;
            if(f.Key=="CG/PARSLEY/1" && (file.Extension.Length!=0 || U32(header) is 0 or >200000 || 4+6L*U32(header)>=file.Length))continue;
            if(f.Key=="DAT/HED" && !File.Exists(Path.ChangeExtension(file.Path,".hed")))continue;
            if(f.Key=="NPA-SG" && (U32(header) is <0x14 or >0xffffff || U32(header)+4L>file.Length))continue;
            if(f.Key=="NPK" && header[3] is not ((byte)'2') and not ((byte)'3'))continue;
            if(f.Key=="NOA" && !HasNoaHeader(header))continue;
            if(f.Key=="SXSTORAGE" && SakanaCompanion(file.Path)==null)continue;
            if(f.Key=="DAT/IGS" && !MayHaveIgsIndex(file.Path,file.Length))continue;
            if(f.Key=="ERI/MULTI" && !HasEriFrameHeader(header))continue;
            if(f.Key=="PAZ" && !LooksLikeMusicaPaz(file,header))continue;
            if(f.Key=="CPZ" && (header.Length<4 || header[3] is not ((byte)'5') and not ((byte)'6') and not ((byte)'7')))continue;
            if(f.Key=="PACK/QLIE" && !HasQlieFooter(file))continue;
            if(f.Key=="SMV" && (file.Length<0x452 || U32(header[4..])!=file.Length || U32(header[8..]) is 0 or >200000))continue;
            if(f.Key==MusicaPakArchive && !LooksLikeMusicaPak(header,file.Length))continue;
            if(f.Key is "MBM" or "PACK/BONK" && Listed(f.Key,file.Name,file.Length)==null)continue;
            if(f.Key=="DAT/PMASTER" && (file.Length<=1056 || U32(header)>200000 || U32(header[4..])>200000 ||
                U32(header[8..])>200000 || U32(header[12..])>200000))continue;
            if(f.Key=="PACK/AIMS" && (U32(header[4..]) is 0 or >200000 || 8+80L*U32(header[4..])>=file.Length))continue;
            if(f.Key=="APP/Csystem" && (U32(header)==0 || 20+2L*U32(header)>=file.Length))continue;
            if(f.Key=="NEKOPACK/3" && (file.Length<=1052 || header.Length<16 || header[8]==(byte)'4'))continue;
            if(f.Key=="CG/DESERT" && (U32(header) is 0 or >200000 || U32(header[4..])<=4+4L*U32(header) ||
                U32(header[4..])+1032L>file.Length))continue;
            if(f.Key=="ANIM/MARBLE" && (header.Length<24 || U32(header) is 0 or >200000 ||
                U32(header[4..])!=33 || U32(header[8..]) is 0 or >4096 || U32(header[12..]) is 0 or >4096 ||
                24+14L*U32(header)>=file.Length))continue;
            if(f.Key=="ANI/PAZ" && (U16(header[2..]) is 0 or >32767 || U32(header[4..])!=0 || 8+11L*U16(header[2..])>=file.Length))continue;
            if(f.Key=="PACK/DX" && (U32(header[4..])<16 || U32(header[4..])>=file.Length))continue;
            if(f.Key=="NEKOPACK/4" && (header.Length<14 || header[9] is not ((byte)'A' or (byte)'S')))continue;
            if(f.Key=="BMX/TRIANGLE" && (U32(header)==0 || 8+4L*U32(header)!=U32(header[4..]) || U32(header[4..])>=file.Length))continue;
            if(f.Key=="CGF" && (header.Length<36 || U32(header)==0 || file.Length>=0x40000000 ||
                (U32(header[20..])&0x3fffffffu)!=4+20L*U32(header) && (U32(header[32..])&0x3fffffffu)!=4+32L*U32(header)))continue;
            if(f.Key=="DAT/CSWARE" && (header.Length<10 || U32(header) is 0 or >200000 || U32(header[4..])<=2 ||
                U32(header[4..])+8L>=file.Length || header[8]!=0x78 || (256*header[8]+header[9])%31!=0))continue;
            if(f.Key=="FFA/DAT" && !File.Exists(CompanionPath(file.Path,f.Key)))continue;
            if(f.Key=="BIN/?" && (U32(header)==0 || 4+8L*U32(header)!=U32(header[4..])))continue;
            if(f.Key=="IMP" && U32(header) is not (0x3d66 or 0x59e8))continue;
            if(f.Key=="NOR" && !header[4..].StartsWith("NRCOMB01\0"u8))continue;
            if(f.Key=="X/RARE" && !File.Exists(CompanionPath(file.Path,f.Key)))continue;
            if(f.Key=="CGD/SPIEL/FRAMES" && (header.Length<12 || U32(header[8..])<=1))continue;
            if(f.Key=="CHR/AIRYU" && AiryuSize(file.Length).Width==0)continue;
            if(f.Key=="ABM/FRAMES" && (header.Length<70 || U16(header[28..])!=1 || U16(header[58..])<2))continue;
            if(f.Key is "H/Xuse" or "BG/Xuse" && !IsSizedXuseResource(file.Name,file.Length,f.Key=="H/Xuse"))continue;
            matches.Add(f.Key);
        }
        return matches.ToArray();
    }
    private static bool FactorName(string name)
    {
        string stem=Path.GetFileNameWithoutExtension(name);
        return stem.Length==5 && stem.StartsWith("pack",StringComparison.OrdinalIgnoreCase) && char.IsAsciiDigit(stem[4]);
    }
    private static uint U32(ReadOnlySpan<byte> b)=>BinaryPrimitives.ReadUInt32LittleEndian(b);
    private static int U16(ReadOnlySpan<byte> b)=>BinaryPrimitives.ReadUInt16LittleEndian(b);
    private static void Check(bool ok)
    {
        if(!ok)throw new InvalidDataException("封包目录、字段或载荷边界不成立");
    }

    private enum Storage { Plain, Xor, Zlib, Lzss, Memory, Pcm, Piz, AdvRunSnf, Shs, Ail, Aoi, Huffman, RepeatingMask, Aff, WestGateWave, Dib, SoftpalWord, DigitalLz, IgaXor, RotateTwo, WillPsp, MixwillXor, NitroPrefix, CriLayla, CadathScript, AdsRle, CherryPrefix, CherryScript, FpkZlc, GigaCompound, AquariumLz, AstLzss, AdvScript, Abogado, PajamasScript, EgoScript, AaruRle, Sys98Lzss, GsPayload, LinLzss, UfLzss, AriLzss, KaguyaBmr, ArStored, ArDeflate, GafRaster, FosterFrame, EpkMissing, PenguinIke, LacSpaceLzss, SpScripts, MaikaBits, RiddleBits, WitchGray, EbgRaster, RasterFrame, NegateBytes, SwapNibbles, DetReferences, WarWave, PrefixRiff, SeraphScript, ArchangelScript, MinkScript, PolarisRuns, CsWareWords, RawDeflate, CabinetEntry, VnDictionary, PackageWords, LazyPcm, ActressPayload, ActressChain, AgsProgression, FlyingShine2, UcomPeriodic, TmrScript, UmaWave, RecFrame, LsdExpand, SquadraLz, CarriereLayer, MorningLzss, DjLineMask, YaneHeaderMask, EushullyWave, UranPayload, PandoraPayload, PrefixedFrame, PnaFrame, GameSystemBase, GameSystemLayer, QliePairs, WaveWithFormat, MinaLines, MinaPicture, PatisserieBgra, Fa2Lz, EbisuImage, XuseBitmap, AiryuBitmap, LilimFrame, InvertedZlib, GxpMask, PackDatWords, RfilPrefix, Cpz1Payload, BmMarker, SgsDistance, PonytailLz, DiceLz, YkRotate, MissingBm, ParsleyBitmap, MusicaFrame, SplitZlib, IpqFrame, TanFrame, RioFrame, SpielFrame, MgrFrame, ButterflyRle, UmeScriptLz, ImpFrame, SohfuLz, SophiaHuffman, LoggLz, RareLz, NekoPack4Payload, TriangleBmx, CgfPrefix, LeafADelta, LeafPackSubtract, BlitzBitmap, UnisonLzs, DebonosuDeflate, Cpz2Payload, PngStamp, BlueGaleFrame, MusicaAniFrame, Neko3Words, MicroVisionLz, GmlTable, Md002Payload, PkzPayload, DesertCg, GameSystemCmpLz, PMasterKey, AimsCipher, EveBpr, BonkSlid, SmvFrame, NcName, NcZlib, AdsBlock, NpfPayload, StackMember, AgsiPayload, CatfLz, DpmBytes, SpackLz, OmiPayload, PcsPrefix, UnityTexture, UnityObjectPending, UnityBinEntry, UnityFsData, UnityFsTexture, UnityFsEncryptedText, UnityAudio, MedScript, MedScriptPending, JamMask, FavoriteAcp, WitchPcd, SplushFlk, KoeiPalette, KoeiCipher, WeaponBgr555, LambdaBlocks, MasysAdp, DaiWrapper, NekoGpc7, LeafKcapTarga, TamamoBlock, MgpkPayload, TanukiBlock, VcPayload, CaramelLze, CaramelTz, KogadoLz, KogadoPrefix, KogadoImage, FltZlib, TailCaf, BdfFrame, GanFrame, PbzEntry, FncMrgBlock, FncMcaFrame, GceStream, VafsAudio, DacPayload, MarbleText, PinkyWave, MnpPayload, MnpFrame, SasCode, SasIarFrame, MaikaMk2Payload, StrikesPayload, TopCatScript, TopCatOgg, TopCatImage, TacticsPayload, PcArcGzip, HfaLenZu, HfaDsc, HfaBse, EllefinPayload, FrontWingVav, KidP2t, EntergramQuickLz, KidLnk, DukePrefix, GPlayPayload, CatBinV1, FrontWingTimeLeap, FrontWingTimeLeapParadise, Af01Lz, DiscoverySplit, KurumiMpk, PiasGraph, MipPicture, SasSepPatch, BroccoliDeflate, AnchorFpd, PureMailLz, LiveMakerVf, PaletteChrFrame, PaletteChrBlend, ParsleyCgPicture, XuseWag, KoeArchive, Glib2Entry, OriginHedPicture, EmonScript, EmonHeader, EmonBitmap, AzRotation, AzIsaac, NitroNpaEntry, NitroNpkEntry, RepiPayload, NoaPayload, SakanaPayload, IgsAesPrefix, DxLibLz, DxLibHuffman, PrimelPcf, EaglsCg, EriFrame, AgsAniFrame, TlgQoiLayer, CsafAes, WarcForest, WarcRio, IceTpw, IkuraScript, IdaMember, HypackMariel, HypackCocotte, LightVnMap, NekoNamedDat, NekoPackedOne, NekoPackedTwo, MusicaPazPayload, EvbAplib, AsdKtoolWave, AsdKtoolPicture, MoonhirFpk, HibikiPrefix, PurpleCpzPayload, LucifenLpk, MalieLibp, Giga273, QliePackMember, RbPackMember, SgbPackMember, SolfaSgfFrame, Unsupported }
    private sealed record Entry(string Name,long Offset,long Length,Storage Method=Storage.Plain,int Expanded=0,byte Key=0,byte[]? Buffer=null,int Channels=0,int Bits=0,IReadOnlyList<SourceRegion>? Regions=null,FrameGeometry? Frame=null,string Role="",
        string? VirtualPathSource=null,string? VirtualPath=null,int? UnityClassId=null,UnityScriptObject? UnityScript=null,string Issue="");
    private sealed class DirectoryReader(FileStream source, CancellationToken token, string? selectedRoot = null,
        UnityFsView? bundleView = null, int? previewSampleLimit = null) : IDisposable
    {
        private int previewBytesRemaining = LocalArchiveReadBudget.MaxDirectoryBytes;
        internal long Length=>bundleView?.Member.Length??source.Length;
        internal FileStream SourceStream=>source;
        internal string[]? RequiredSourcePaths { get; set; }
        internal UnityFsView? BundleView=>bundleView;
        internal UnityFsPack? UnityBundle {get;set;}
        internal QliePackPayload? QliePayload {get;set;}
        internal NekoSpriteProfile? NekoSpriteCrypto {get;set;}
        internal PurpleCpzState? PurpleCpzPayload {get;set;}
        internal ConsoleLayArchive? ConsoleLay {get;set;}
        internal LegacyPictures.GaleXFrame[]? GaleXFrames {get;set;}
        internal TlgLayers? TlgQoiLayers {get;set;}
        internal LucifenPayload? LucifenCrypto {get;set;}
        internal MalieProfile? MalieCrypto {get;set;}
        internal string Stem=>Path.GetFileNameWithoutExtension(source.Name);
        internal string FileName=>Path.GetFileName(source.Name);
        internal string PathName=>source.Name;
        internal string Root=>selectedRoot??Path.GetDirectoryName(source.Name)!;
        internal readonly List<Entry> Rows=[];
        internal FileStream OpenCompanion(string path)
        {
            ProjectOrganizer.CheckPath(Root, path);
            return File.OpenRead(path);
        }
        internal byte[] Read(long offset,int size,int limit=32*1024*1024)
        {
            Check(offset>=0 && offset<=Length && size>=0 && size<=limit && size<=Length-offset);
            if (previewSampleLimit.HasValue)
            {
                token.ThrowIfCancellationRequested();
                if (size > previewBytesRemaining) throw new InvalidDataException("本机旧式封包超过累计目录读取预算。");
                previewBytesRemaining -= size;
            }
            if(bundleView!=null)return bundleView.Pack.Read(bundleView.Member.Offset+offset,size);
            source.Position=offset;
            var data=new byte[size];source.ReadExactly(data);return data;
        }
        internal uint Dword(long pos)=>U32(Read(pos,4));
        internal int Word(long pos)=>U16(Read(pos,2));
        internal int Byte(long pos)=>Read(pos,1)[0];
        internal string CString(long pos,long end,int max=1024)
        {
            Check(pos>=0 && pos<end && end<=Length);
            return LegacyArchives.CString(Read(pos,(int)Math.Min(max,end-pos)),true);
        }
        internal void Add(string name,long pos,long size,Storage method=Storage.Plain,int expanded=0,byte key=0,int channels=0,int bits=0,byte[]? mask=null,IReadOnlyList<SourceRegion>? regions=null,FrameGeometry? frame=null,string role="",string issue="")
        {
            token.ThrowIfCancellationRequested();
            Check(Rows.Count<200000 && pos>=0 && size>=0 && (regions!=null || pos<=Length && size<=Length-pos));
            Rows.Add(new(CatalogArchives.SafeName(name),pos,size,method,expanded,key,Buffer:mask,Channels:channels,Bits:bits,Regions:regions,Frame:frame,Role:role,Issue:issue));
        }
        internal void Memory(string name,byte[] bytes)
        {
            Check(Rows.Count<200000 && bytes.Length>0);
            Rows.Add(new(CatalogArchives.SafeName(name),0,Length,Storage.Memory,Buffer:bytes));
        }
        internal string Auto(string name,long pos,long size)
        {
            if (previewSampleLimit is int limit && Rows.Count >= limit) return name;
            int end=(int)Math.Min(size,12);
            var h=Read(pos,end);
            string? ext=h.Length>=4 && h[0]==137 && At(h.AsSpan(1),"PNG"u8)?".png":At(h,"RIFF"u8) && end>=12 && At(h.AsSpan(8),"WAVE"u8)?".wav":
                At(h,"OggS"u8)?".ogg":At(h,"BM"u8)?".bmp":
                h.Length>=3 && h[0]==255 && h[1]==216 && h[2]==255?".jpg":null;
            return ext==null?name:Path.ChangeExtension(name,ext);
        }
        internal CancellationToken Cancellation=>token;
        public void Dispose()=>UnityBundle?.Dispose();
    }

    private static bool At(ReadOnlySpan<byte> input,ReadOnlySpan<byte> prefix)=>input.StartsWith(prefix);
    private static string CString(ReadOnlySpan<byte> bytes,bool terminated=false,Encoding? encoding=null)
    {
        int end=bytes.IndexOf((byte)0);
        Check(!terminated || end>=0);
        var name=(encoding??Japanese).GetString(end<0?bytes:bytes[..end]);
        Check(!string.IsNullOrWhiteSpace(name));
        return name;
    }
    private static int Count(long count)
    {
        Check(count is >0 and <=200000);
        return (int)count;
    }
    private static int Whole(long bytes,int width)=>Count(bytes%width==0?bytes/width:0);

    internal static int Inspect(FileStream source,string key,CancellationToken token,string root)
    {
        using var reader=new DirectoryReader(source,token,root);
        Parse(reader,key);
        return reader.Rows.Count;
    }

    private static void Parse(DirectoryReader reader,string key)
    {
        var source=reader.SourceStream;
        var h=reader.Read(0,(int)Math.Min(96L,source.Length));
        var f=ByKey[key];
        bool hasSignature=At(h,f.Signature) || key==UnityGame.Bundle && HasUnityFsSignature(h,out _) ||
            key=="A5R" && PinkyStamp(h) || (key is "MFS" or "DPM") && At(h,"MZ"u8) || key=="PKK" && U32(h)==0x695ecd6f;
        Check(hasSignature && (f.Extension.Length==0 || f.Extension.Split('|').Contains(Path.GetExtension(source.Name).ToLowerInvariant())) &&
            (f.Name==null || f.Name.Equals(reader.FileName,StringComparison.OrdinalIgnoreCase)));
        if(key=="RIO")ReadRugpStandaloneRio(reader);
        else if(key==MusicaPakArchive)ReadMusicaPak(reader);
        else if(key==HibikiDatArchive)ReadHibikiDat(reader);
        else if(key=="ARD/ADVRUN")ReadAdvRun(reader);
        else if(IsConsoleArchive(key))ReadConsoleArchive(reader,key);
        else if(IsExtendedConsoleArchive(key))ReadExtendedConsoleArchive(reader,key);
        else if(IsConsolePs2Archive(key))ReadConsolePs2Archive(reader,key);
        else if(IsClassicDirectoryArchive(key))ReadClassicDirectory(reader,key);
        else if(IsCatAndFrontWingArchive(key))ReadCatAndFrontWingArchive(reader,key);
        else if(IsDiscoveryLunePiasArchive(key))ReadDiscoveryLunePiasArchive(reader,key);
        else if(IsBroccoliAnchorArchive(key))ReadBroccoliAnchorArchive(reader,key);
        else if(key=="GAL/X")ReadLiveMakerGaleDirectory(reader);
        else if(key=="DAT/vf")ReadLiveMakerVf(reader);
        else if(key=="EXE")ReadPeResources(reader);
        else if(key=="EXE/NE")ReadNeResources(reader);
        else if(IsXuseMediaArchive(key))ReadXuseMediaArchive(reader,key);
        else if(key=="SXSTORAGE")ReadSakanaArchive(reader);
        else if(key=="DAT/IGS")ReadIgsArchive(reader);
        else if(key is "ASD/SPIEL" or "ASD/KTOOL")ReadAsd(reader,key=="ASD/KTOOL");
        else if(key=="FPK/MOONHIR")ReadMoonhirFpk(reader);
        else if(key=="ANI")ReadAgsAni(reader);
        else if(key==TlgQoiArchiveKey)ReadTlgQoiArchive(reader);
        else if(IsAzArchive(key))ReadAzArchive(reader,key);
        else if(key=="DATA/Csystem")ReadCsystemData(reader);
        else if(key=="ARC/Cyberworks/2")ReadBellArchive(reader,key);
        else if(IsDxLibArchive(key))ReadDxLibArchive(reader,key);
        else if(key=="PCF")ReadPcfArchive(reader);
        else if(key=="PAK/EAGLS")ReadEaglsArchive(reader);
        else if(key=="CSAF")ReadCsafArchive(reader);
        else if(key is "WAR" or "WAR/1.0")ReadLegacyWarc(reader,key=="WAR/1.0");
        else if(key=="DAT/GX4LIB")ReadGx4Archive(reader);
        else if(key=="GRP/ICE")ReadIceGrp(reader);
        else if(key=="IKURA/GDL")ReadIkuraGdl(reader);
        else if(key=="IDA")ReadIda(reader);
        else if(key=="SERAPH/ARCH")ReadSeraphImages(reader);
        else if(key=="MCDAT/LightVN")ReadLightVnArchive(reader);
        else if(key=="PAK/HyPack")ReadHypack(reader);
        else if(key=="EVB")ReadEvbArchive(reader);
        else if(key=="DXR")ReadDirectorArchive(reader);
        else if(key=="SWF")ReadSwfArchive(reader);
        else if(key=="ALL/GIGA")ReadGiga273(reader);
        else if(key=="LPK")ReadLucifenLpk(reader);
        else if(key=="LIBP")ReadMalieLibp(reader);
        else if(key=="PP/ILLUSION")ReadIllusionPp(reader);
        else if(key=="FLAT")ReadFlatArchive(reader);
        else if(key=="HIP/ARC")ReadHipArchive(reader);
        else if(key=="FAR/DC")ReadMinoriFar(reader);
        else if(key=="NEKO/SPR")ReadNekoSpriteDat(reader);
        else if(key=="DPNG/ARC")ReadDpngArchive(reader);
        else if(key=="SEC4")ReadSolfaSec4(reader);
        else if(key=="SGF/SAS")ReadSolfaSgf(reader);
        else if(key=="ARC/ZENOS")ReadRpmZenos(reader);
        else if(key=="ARCH")ReadZeroNovelArch(reader);
        else if(key=="PAC/PLANTECH")ReadPlanTechPac(reader);
        else if(key=="RBPACK")ReadRbPack(reader);
        else if(key=="SGBPACK")ReadSgbPack(reader);
        else if(key=="TAD")ReadTad(reader);
        else if(!ReadTable(reader,key))ReadVariable(reader,key);
        Check(reader.Rows.Count>0 || key==UnityGame.Serialized);
    }

    internal static IEnumerable<ResourceSlice> Read(string path,string key,CancellationToken token,Action<string,string,string>? reject,
        string? root = null, int? previewSampleLimit = null)
    {
        using var source=File.OpenRead(path);
        using var reader=new DirectoryReader(source,token,root,previewSampleLimit: previewSampleLimit);
        Parse(reader,key);
        if(key is "LAY/MAGES" or "MZP")
        {
            foreach(var slice in ReadConsoleLayerPayloads(reader,key,token,reject))yield return slice;
            yield break;
        }
        if(key=="NEKO/SPR")
        {
            foreach(var slice in ReadNekoSpriteMembers(reader,token))yield return slice;
            yield break;
        }
        if(key=="GAL/X")
        {
            foreach(var slice in ReadLiveMakerGaleMembers(reader,token,reject))yield return slice;
            yield break;
        }
        if(key=="EXE")
        {
            foreach(var slice in ReadPeResourceMembers(reader,token))yield return slice;
            yield break;
        }
        var frames=new FrameSequence();
        var rio=key=="S25/RIO"?LegacyPictures.ReadRioDirectory(source,token,true):null;
        var cabinet=key=="CAB"?WindowsCabinet.Expand(source,reader.Dword(8),reader.Rows.Select(e=>new WindowsCabinet.CabinetItem(e.Name,e.Expanded)).ToArray(),token):null;
        for(int i=0;i<reader.Rows.Count;i++)
        {
            token.ThrowIfCancellationRequested();
            Entry e=reader.Rows[i];
            if(e.Method==Storage.MusicaPazPayload && (e.Bits&3)!=0 && (e.Bits&4)==0)
            {
                yield return new(path,e.Name,e.Offset,e.Channels,Decoder:key)
                {
                    ArchiveIndex=i, OriginalName=e.Name, Regions=e.Regions,
                    OpenPayload=()=>new PazMovieStream(e,token),
                };
                continue;
            }
            byte[]? normalized=null;
            try {
                normalized=e.Method switch {
                    Storage.AgsProgression or Storage.FlyingShine2 or Storage.UcomPeriodic or Storage.TmrScript or
                    Storage.UmaWave or Storage.RecFrame or Storage.LsdExpand or Storage.SquadraLz=>
                        RestoreLegacyPack(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.CarriereLayer=>RestoreCarriereLayer(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),token),
                    Storage.MorningLzss=>LegacyCompression.Lzss(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),
                        token,e.Expanded==0?null:e.Expanded,fill:e.Key,ringStart:0xff0),
                    Storage.DjLineMask or Storage.YaneHeaderMask=>RestoreTextArchiveEntry(
                        reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.EushullyWave=>RestoreEushullyWave(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput)),
                    Storage.UranPayload=>RestoreUranEntry(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.PandoraPayload=>RestorePandoraEntry(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Expanded,token),
                    Storage.PrefixedFrame=>PrefixedImage(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Buffer!),
                    Storage.KidP2t=>PrefixedImage(LegacyCompression.Lzss(
                        reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),token,e.Expanded),e.Buffer!),
                    Storage.EntergramQuickLz=>RestoreEntergramQuickLz(
                        reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),token),
                    Storage.KidLnk=>RestoreKidLnk(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),token),
                    Storage.DukePrefix=>RestoreDukeMember(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Buffer!,token),
                    Storage.CatBinV1=>RestoreCatBinV1(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Offset,token),
                    Storage.FrontWingTimeLeap=>RestoreTimeLeapDat(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),token),
                    Storage.FrontWingTimeLeapParadise=>RestoreTimeLeapParadise(
                        reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.DiscoverySplit=>RestoreDiscoverySplit(reader,e,token),
                    Storage.KurumiMpk=>RestoreKurumiBlock(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),token),
                    Storage.PiasGraph=>RestorePiasGraph(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.BroccoliDeflate=>RestoreBroccoliDeflate(e,token),
                    Storage.AnchorFpd=>RestoreAnchorFpd(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.PureMailLz=>RestorePureMailLz(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Expanded,token),
                    Storage.LiveMakerVf=>RestoreLiveMakerVf(e,token,IsLiveMakerExecutable(path)),
                    Storage.XuseWag=>RestoreXuseWag(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.KoeArchive=>RestoreKoeArchive(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.PnaFrame=>PnaImage(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Frame!,token),
                    Storage.GameSystemBase=>LegacyPictures.GameSystemBasePng(
                        reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Frame!.Width,e.Frame.Height,token),
                    Storage.GameSystemLayer=>LegacyPictures.GameSystemLayerPng(
                        reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Frame!.Width,e.Frame.Height,token),
                    Storage.QliePairs=>RestoreQliePairs(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),token),
                    Storage.WaveWithFormat=>WrapArchiveWave(e.Buffer!,
                        reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput)),
                    Storage.MinaLines=>RestoreMinaLines(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),token),
                    Storage.MinaPicture=>RestoreMinaPicture(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Frame!,token),
                    Storage.PatisserieBgra=>RestorePatisseriePicture(
                        reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Frame!,token),
                    Storage.Fa2Lz=>RestoreFa2(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Expanded,token),
                    Storage.EbisuImage=>RestoreEbisu(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.XuseBitmap=>LegacyPictures.ReadXusePng(e.Frame!.Width,e.Frame.Height,
                        reader.Read(e.Offset,checked((int)e.Length)),e.Key!=0,token),
                    Storage.AiryuBitmap=>LegacyPictures.AiryuBgrPng(e.Frame!.Width,e.Frame.Height,
                        reader.Read(e.Offset,checked((int)e.Length)),token),
                    Storage.LilimFrame=>RestoreLilimFrame(reader,e,frames,token),
                    Storage.SgsDistance or Storage.PonytailLz or Storage.DiceLz or Storage.YkRotate or
                    Storage.MissingBm or Storage.ParsleyBitmap or Storage.MusicaFrame=>
                        ReadLegacyResourcePayload(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.SplitZlib=>ReadSplitZlib(e,token),
                    Storage.ButterflyRle or Storage.UmeScriptLz or Storage.ImpFrame or Storage.SohfuLz or
                    Storage.SophiaHuffman or Storage.LoggLz or Storage.RareLz=>
                        DecodeSecondaryPayload(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.NekoPack4Payload or Storage.TriangleBmx or Storage.CgfPrefix or Storage.LeafADelta or
                    Storage.LeafPackSubtract or Storage.BlitzBitmap or Storage.UnisonLzs or Storage.DebonosuDeflate=>
                        RestoreResourceBundle(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.Cpz2Payload or Storage.PngStamp or Storage.BlueGaleFrame or Storage.MusicaAniFrame=>
                        RestoreAnimationArchiveEntry(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.UnityObjectPending=>throw new InvalidDataException(Encoding.UTF8.GetString(e.Buffer!)),
                    Storage.FncMrgBlock=>RestoreFncMrg(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.TopCatScript or Storage.TopCatOgg or Storage.TopCatImage=>RestoreTopCat(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.PcArcGzip=>RestorePcArcGzip(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),token),
                    Storage.EllefinPayload=>RestoreEllefin(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.FrontWingVav=>RestoreFrontWingVav(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.GPlayPayload=>RestoreGPlayPayload(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Name,token),
                    Storage.Af01Lz=>RestoreKaguyaAf01(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Expanded,token),
                    Storage.MipPicture=>RestoreMipPicture(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),token),
                    Storage.SasSepPatch=>RestoreSasSepPatch(reader,e,token),
                    Storage.PaletteChrFrame=>RestoreChrPng(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Frame!.X,e.Frame.Y),
                    Storage.PaletteChrBlend=>RestoreChrBlend(reader,e,token),
                    Storage.ParsleyCgPicture=>RestoreParsleyCg(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.Glib2Entry=>RestoreGlib2Entry(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Buffer!,token),
                    Storage.OriginHedPicture=>RestoreOriginHedPicture(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.EmonScript=>RestoreEmonScript(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.EmonHeader=>RestoreEmonHeader(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e),
                    Storage.EmonBitmap=>RestoreEmonBitmap(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.NitroNpaEntry=>RestoreNitroNpa(reader,e,token),
                    Storage.AgsAniFrame=>RestoreAgsAniFrame(reader,e,frames,i,token),
                    Storage.TlgQoiLayer=>RestoreTlgQoiLayer(reader.TlgQoiLayers!,e.Bits,token),
                    Storage.AsdKtoolWave=>RestoreAsdKtoolWave(reader,e,token),
                    Storage.AsdKtoolPicture=>RestoreAsdKtoolPicture(reader,e,token),
                    Storage.MoonhirFpk=>RestoreMoonhirFpk(reader,e,token),
                    Storage.SakanaPayload=>RestoreSakanaPayload(reader,e,token),
                    Storage.IgsAesPrefix=>RestoreIgsPayload(reader,e,token),
                    Storage.NitroNpkEntry=>RestoreNitroNpk(reader,e,token),
                    Storage.RepiPayload=>RestoreRepi(reader,e,token),
                    Storage.NoaPayload=>RestoreNoa(reader,e,token),
                    Storage.EriFrame=>RestoreEriFrame(reader,e,frames,i,token),
                    Storage.NekoNamedDat or Storage.NekoPackedOne or Storage.NekoPackedTwo=>RestoreNekoPacket(reader,e,token),
                    Storage.MusicaPazPayload=>RestoreMusicaPaz(e,token),
                    Storage.PurpleCpzPayload=>RestorePurpleCpz(reader,e,token),
                    Storage.QliePackMember=>RestoreQliePack(reader,i,token),
                    Storage.RbPackMember=>RestoreRbPackMember(reader,e,token),
                    Storage.SgbPackMember=>RestoreSgbPackMember(reader,e,token),
                    Storage.SolfaSgfFrame=>RestoreSolfaSgfFrame(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),token),
                    Storage.TacticsPayload=>RestoreTactics(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Expanded,e.Buffer,e.Bits==1,token),
                    Storage.SasCode=>RestoreSasCode(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),token),
                    Storage.SasIarFrame=>RestoreSasIar(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Bits,token),
                    Storage.MaikaMk2Payload=>RestoreMaikaMk2(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.StrikesPayload=>RestoreStrikesEntry(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.DacPayload=>ExpandDac(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.MarbleText=>ExpandMarble(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.PinkyWave=>RestorePinkyWave(reader,e,token),
                    Storage.MnpPayload or Storage.MnpFrame=>RestoreMnp(reader,e,token),
                    Storage.GceStream=>ExpandGce(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Expanded,token),
                    Storage.VafsAudio=>ExpandVafs(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.FncMcaFrame=>RestoreFncMca(reader,e,token),
                    Storage.BdfFrame=>RestoreZyxFrame(reader,e,frames,token),
                    Storage.GanFrame=>RestoreGanFrame(reader,i,frames,token),
                    Storage.PbzEntry=>RestorePvnsEntry(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.FltZlib=>RestoreFltZlib(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.TailCaf=>ExpandTailCaf(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),token),
                    Storage.CaramelLze=>RestoreCaramelLze(
                        reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.CaramelTz=>RestoreCaramelParts(reader,e,token),
                    Storage.KogadoLz or Storage.KogadoPrefix or Storage.KogadoImage=>RestoreKogado(
                        reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.TamamoBlock=>RestoreTamamoBlock(
                        reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Expanded,e.Key,e.Buffer!,token),
                    Storage.MgpkPayload=>RestoreMgpk(
                        reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Buffer!,e.Key!=0,token),
                    Storage.TanukiBlock=>RestoreTanukiBlock(
                        reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.VcPayload=>RestoreCircusVc(
                        reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.LeafKcapTarga=>RestoreLeafKcapTarga(
                        reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.MasysAdp=>LegacyAudio.MasysAdpcm(
                        reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Channels,e.Bits,e.Expanded,token),
                    Storage.DaiWrapper=>RestoreDaiWrapper(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),token),
                    Storage.NekoGpc7=>RestoreNekoGpc7(
                        reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Expanded,e.Key!=0,token),
                    Storage.KoeiPalette=>LegacyPictures.ReadKoeiPalette(
                        reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Frame!.Width,e.Frame.Height,token),
                    Storage.KoeiCipher=>RestoreKoeiCipher(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),token),
                    Storage.WeaponBgr555=>LegacyPictures.ReadWeaponBgr555(
                        reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Frame!.Width,e.Frame.Height,token),
                    Storage.LambdaBlocks=>ExpandLax(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Expanded,token),
                    Storage.FavoriteAcp=>ExpandFavoriteAcp(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Expanded,token),
                    Storage.WitchPcd=>RestoreWitchPcd(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Frame!,token),
                    Storage.SplushFlk=>RestoreSplushFlk(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Key,token),
                    Storage.MedScript=>RestoreMedScript(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Buffer!,token),
                    Storage.MedScriptPending=>throw new InvalidDataException("MED 脚本缺少唯一可验证的同作方案。"),
                    Storage.JamMask=>JamMask(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),token),
                    Storage.UnityBinEntry=>RestoreUnityBin(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput)),
                    Storage.UnityFsData=>reader.UnityBundle!.Read(e.Offset,checked((int)e.Length)),
                    Storage.UnityFsEncryptedText=>RestoreUnityFsText(reader.UnityBundle!.Read(e.Offset,checked((int)e.Length)),token),
                    Storage.UnityTexture or Storage.UnityFsTexture=>RestoreUnityTexture(reader,e,token),
                    Storage.UnityAudio=>RestoreUnityAudio(reader,e,token),
                    Storage.DpmBytes=>RestoreDpm(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Buffer!,token),
                    Storage.SpackLz=>RestoreSpack(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Expanded,token),
                    Storage.OmiPayload=>RestoreOmi(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.PcsPrefix=>RestorePcs(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e),
                    Storage.AgsiPayload=>RestoreAgsi(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.CatfLz=>RestoreCatf(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Expanded,token),
                    Storage.AdsBlock=>AdsTransform(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),
                        e.Offset,e.Buffer!,token),
                    Storage.NpfPayload=>NpfXor(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),
                        e.Expanded,e.Key,token),
                    Storage.StackMember=>RestoreStackMember(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.NcName or Storage.NcZlib=>DecodeNc(
                        reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.SmvFrame=>LegacyPictures.DecodeSmvFrame(
                        reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Buffer!,token),
                    Storage.BonkSlid=>DecodeBonkSlid(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Expanded,token),
                    Storage.PMasterKey or Storage.AimsCipher or Storage.EveBpr=>
                        DecodeProfiledDatabase(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.Neko3Words or Storage.MicroVisionLz or Storage.GmlTable or Storage.Md002Payload or
                    Storage.PkzPayload or Storage.DesertCg or Storage.GameSystemCmpLz=>
                        DecodeIndexedGamePackage(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.IpqFrame=>LegacyPictures.ReadIpfChunk(
                        reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Buffer,token).Body,
                    Storage.TanFrame=>RestoreTanFrame(reader,e,frames,token),
                    Storage.RioFrame=>RestoreRioFrame(source,e,rio!,token),
                    Storage.MgrFrame=>LegacyPictures.DecodeMgrBitmap(LegacyPictures.ExpandMgr(
                        reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Expanded,token),true,token).Body,
                    Storage.SpielFrame=>LegacyPictures.ReadSpielRaster(
                        reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Frame!.Width,e.Frame.Height,
                        e.Frame.Depth*8,e.Frame.Packing,token).Body,
                    Storage.InvertedZlib or Storage.GxpMask or Storage.PackDatWords or Storage.RfilPrefix or
                    Storage.Cpz1Payload or Storage.BmMarker=>
                        RestoreSupplementalPayload(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.Memory=>e.Buffer,
                    Storage.AdvRunSnf=>RestoreAdvRunSnf(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Buffer!,token),
                    Storage.CabinetEntry=>cabinet![i],
                    Storage.VnDictionary or Storage.PackageWords or Storage.LazyPcm or Storage.ActressPayload or Storage.ActressChain=>
                        ProfiledPayload(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.Unsupported=>throw new InvalidDataException("目录可读，条目变体未通过解析验证"),
                    Storage.NegateBytes or Storage.SwapNibbles or Storage.DetReferences or Storage.WarWave or Storage.PrefixRiff or
                    Storage.ArchangelScript or Storage.SeraphScript or Storage.MinkScript or Storage.PolarisRuns or Storage.CsWareWords or Storage.RawDeflate=>
                        AdditionalArchivePayload(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.RasterFrame=>RestoreRasterFrame(reader,e,frames,token),
                    Storage.Shs=>RestoreShs(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Expanded,e.Key!=0,token),
                    Storage.Ail=>DecodeAil(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Expanded,token),
                    Storage.Huffman=>LegacyCompression.Huffman(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Expanded,token),
                    Storage.AzRotation or Storage.AzIsaac=>RestoreAzEncrypted(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.DxLibLz or Storage.DxLibHuffman=>RestoreDxPacked(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.PrimelPcf=>RestorePcfMember(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.EaglsCg=>RestoreEaglsCg(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.CsafAes=>RestoreCsafEntry(reader,e,token),
                    Storage.WarcForest or Storage.WarcRio=>RestoreLegacyWarc(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.IceTpw=>LegacyCompression.Tpw(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),token),
                    Storage.IkuraScript=>RestoreIkuraScript(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),token),
                    Storage.IdaMember=>RestoreIdaMember(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.HypackMariel or Storage.HypackCocotte=>RestoreHypack(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.LightVnMap=>RestoreLightVn(e,token),
                    Storage.EvbAplib=>RestoreEvbMember(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Expanded,token),
                    Storage.Giga273=>UnpackGiga273(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Expanded,token),
                    Storage.LucifenLpk=>RestoreLucifenMember(reader,e,token),
                    Storage.MalieLibp=>RestoreMalieMember(reader,e,token),
                    Storage.HibikiPrefix when e.Regions==null=>DecodeHibikiPrefix(
                        reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Buffer!),
                    Storage.RepeatingMask=>MaskArchiveBytes(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Buffer!,e.Key,token),
                    Storage.Aff=>PrefixMask(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Buffer!),
                    Storage.WestGateWave=>WestGateWave(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput)),
                    Storage.SoftpalWord=>SoftpalWords(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),token),
                    Storage.CadathScript=>RestoreCadath(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),token),
                    Storage.AdsRle=>RestoreAds(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),token),
                    Storage.CherryPrefix or Storage.CherryScript=>RestoreCherry(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Method,token),
                    Storage.FpkZlc=>RestoreFpk(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),token),
                    Storage.GigaCompound=>LegacyCompression.Lzss(LegacyCompression.Huffman(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),
                        checked((int)U32(e.Buffer!)),token),token,e.Expanded),
                    Storage.AquariumLz=>RestoreAquarium(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Expanded,token),
                    Storage.AstLzss or Storage.AdvScript or Storage.Abogado or Storage.PajamasScript or Storage.EgoScript or
                    Storage.AaruRle or Storage.Sys98Lzss or Storage.GsPayload or Storage.LinLzss or Storage.UfLzss=>
                        RestoreArchiveDirectoryPayload(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.PenguinIke or Storage.LacSpaceLzss or Storage.SpScripts or Storage.MaikaBits or
                    Storage.RiddleBits or Storage.WitchGray or Storage.EbgRaster=>ReadSizedArchivePayload(
                        reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.ArStored or Storage.ArDeflate=>ReadPalmEntry(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.GafRaster=>RestoreGaf(reader.Read(e.Offset,checked((int)e.Length)),e.Channels,e.Bits,token),
                    Storage.FosterFrame=>LegacyPictures.FosterFrame(source,e.Offset,e.Key!=0,token).Body,
                    Storage.AriLzss=>RestoreKaguya(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Expanded,true,token,stopAtZero:true),
                    Storage.KaguyaBmr=>LinkBmr(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),token),
                    Storage.EpkMissing=>throw new InvalidDataException("条目需要后续分卷，当前游戏目录未读全"),
                    Storage.CriLayla=>RestoreCriLayla(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),token),
                    Storage.DigitalLz=>RestoreDigital(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),token),
                    Storage.HfaLenZu or Storage.HfaDsc or Storage.HfaBse=>
                        RestoreHfaPayload(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.WillPsp=>RestoreWillPsp(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),token),
                    Storage.IgaXor or Storage.RotateTwo or Storage.MixwillXor or Storage.NitroPrefix=>
                        RestorePositionXor(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e,token),
                    Storage.Dib=>WrapDib(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput)),
                    Storage.Aoi=>DecodeAoi(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),checked((uint)e.Offset),token),
                    Storage.Pcm=>GameAudioPorts.MakeWave(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),e.Channels,e.Expanded,e.Bits),
                    Storage.Zlib=>LegacyCompression.Inflate(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),token,e.Expanded==0?null:e.Expanded),
                    Storage.Lzss=>LegacyCompression.Lzss(reader.Read(e.Offset,checked((int)e.Length),LegacyCompression.MaxOutput),token,e.Expanded==0?null:e.Expanded),
                    _=>null
                };
            }catch(Exception ex) when(ex is InvalidDataException or IOException or OverflowException){
                if(e.Method is Storage.TanFrame or Storage.BdfFrame or Storage.EriFrame or Storage.AgsAniFrame)frames.Previous=null;
                reject?.Invoke(path,e.Name,ex.Message);continue;
            }
            string name=e.Method is Storage.GafRaster or Storage.FosterFrame or Storage.WitchGray or Storage.EbgRaster or Storage.RasterFrame or Storage.RecFrame or Storage.PnaFrame or Storage.GameSystemBase or Storage.GameSystemLayer or Storage.MinaPicture or Storage.PatisserieBgra or
                Storage.EbisuImage or Storage.XuseBitmap or Storage.AiryuBitmap or Storage.LilimFrame or Storage.ParsleyBitmap or Storage.MusicaFrame or
                Storage.IpqFrame or Storage.TanFrame or Storage.RioFrame or Storage.SpielFrame or Storage.MgrFrame or Storage.ImpFrame or Storage.BlitzBitmap or Storage.MusicaAniFrame or Storage.DesertCg or Storage.SmvFrame or Storage.UnityTexture or Storage.UnityFsTexture or Storage.WitchPcd or Storage.KoeiPalette or Storage.WeaponBgr555 or Storage.LeafKcapTarga or Storage.KogadoImage or Storage.BdfFrame or Storage.GanFrame or Storage.FncMcaFrame or Storage.MnpFrame?
                Path.ChangeExtension(e.Name,".png"):e.Name;
            if((IsNonColor(key) || key is "ADS" or "DAT/CATF" or "UNITY/FS") && normalized!=null && Path.GetExtension(name).Length==0)
                name=DecodedMediaName(name,normalized);
            if(e.Method==Storage.PngStamp || key=="PACK/DX" && e.Method==Storage.NegateBytes)
                name=DecodedMediaName(name,normalized!);
            if(key=="MMA" && Path.GetExtension(name).Length==0)
                name=normalized==null?reader.Auto(name,e.Offset,e.Length):DecodedMediaName(name,normalized);
            if(key=="PLA" || key=="BYTES/UNITY" && Path.GetExtension(name).Length==0)
                name=reader.Auto(name,e.Offset,e.Length);
            if(key is "BIN/UME" or "BIN/OZ" or "PAC/DAI" && normalized!=null && Path.GetExtension(name).Length==0)
                name=DecodedMediaName(name,normalized);
            if(key is "GPC7" or "TAC" && normalized!=null && Path.GetExtension(name).Length==0)name=GpcPreviewName(name,normalized);
            if(key=="DATA/Csystem")name=normalized==null?reader.Auto(name,e.Offset,e.Length):DecodedMediaName(name,normalized);
            if(key=="SERAPH/ARCH")name=normalized==null?reader.Auto(name,e.Offset,e.Length):DecodedMediaName(name,normalized);
            if(e.Method==Storage.KogadoPrefix && normalized!=null)name=DecodedMediaName(name,normalized);
            if(key=="PAK/VC" && normalized!=null && Path.GetExtension(name).Equals(".cps",StringComparison.OrdinalIgnoreCase))
                name=DecodedMediaName(name,normalized);
            if(key=="DAT/FLK")
                name=normalized==null?reader.Auto(name,e.Offset,e.Length):DecodedMediaName(name,normalized);
            if(e.Method==Storage.PcArcGzip)name=e.Name[..^3];
            if(key=="GAR/SAS5")name=GarMemberName(reader,e);
            if(e.Method is Storage.AgsAniFrame or Storage.TlgQoiLayer)name=Path.ChangeExtension(e.Name,".png");
            if(e.Method==Storage.AsdKtoolPicture)name=Path.ChangeExtension(e.Name,".png");
            if(e.Method==Storage.AsdKtoolWave)name=Path.ChangeExtension(e.Name,".wav");
            if(key=="ASD/SPIEL" && e.Bits==2)name=Path.ChangeExtension(e.Name,".mp3");
            if(e.Method==Storage.ParsleyCgPicture)name=Path.ChangeExtension(e.Name,".png");
            if(e.Method==Storage.OriginHedPicture)name=Path.ChangeExtension(e.Name,".png");
            else if(key=="DAT/HED" && Path.GetExtension(name).Length==0)name=reader.Auto(name,e.Offset,e.Length);
            if(e.Method==Storage.EmonBitmap)name=Path.ChangeExtension(e.Name,".png");
            if(e.Method==Storage.EriFrame)name=e.Name+".png";
            if(e.Method==Storage.CgfPrefix)name=Path.ChangeExtension(name,".iaf");
            if(e.Method==Storage.TriangleBmx || key=="BMX/TRIANGLE" && Path.GetExtension(name).Length==0)
                name=normalized==null?reader.Auto(name,e.Offset,e.Length):DecodedMediaName(name,normalized);
            if(key is "FFA/DAT" or "FFA/JDAT" && e.Method==Storage.Lzss && normalized!=null)
                name=DecodedMediaName(name,normalized);
            if(key=="SG/cOBJ")name=Path.ChangeExtension(name,".sg");
            if(e.Method==Storage.WaveWithFormat)name=Path.ChangeExtension(name,".wav");
            if(key=="DAT/ARCH" && e.Method==Storage.ArchangelScript)name=Path.ChangeExtension(name,".scr");
            else if(key is "DAT/ARCH" or "DAT/YOX" or "BIN/?" && Path.GetExtension(name).Length==0)
                name=normalized==null?reader.Auto(name,e.Offset,e.Length):DecodedMediaName(name,normalized);
            if(e.Method is Storage.BmMarker or Storage.MissingBm)name=Path.ChangeExtension(name,".bmp");
            else if(key=="MPK/HG" && Path.GetExtension(name).Length==0)name=reader.Auto(name,e.Offset,e.Length);
            if(key is "BND" or "QPK" or "MCD/TSD" && Path.GetExtension(name).Length==0)
                name=normalized==null?reader.Auto(name,e.Offset,e.Length):DecodedMediaName(name,normalized);
            if(key=="DAT/LAZYCREW")name=e.Method==Storage.LazyPcm?Path.ChangeExtension(name,".wav"):reader.Auto(name,e.Offset,e.Length);
            if(e.Method is Storage.WarWave or Storage.PrefixRiff || key=="AWF" && e.Method==Storage.Pcm)name=Path.ChangeExtension(name,".wav");
            else if(key=="WAR2/SAS5" && e.Method==Storage.Plain)name=reader.Auto(name,e.Offset,e.Length);
            if(normalized!=null && (key=="GsData" && Path.GetExtension(name).Length==0 ||
                key=="BIN/Dogenzaka" && Path.GetExtension(name) is "" or ".waz" ||
                key=="ARC/ADVENGINE" && name.EndsWith(".cmp",StringComparison.OrdinalIgnoreCase) ||
                key=="ABMP/QLIE" && Path.GetExtension(name).Length==0))
                name=DecodedMediaName(name,normalized);
            byte[]? previewPng=null;
            string issue=e.Issue;
            if(key=="DXR" && name.EndsWith(".STXT",StringComparison.Ordinal))name=Path.ChangeExtension(name,".txt");
            if(key=="SWF" && normalized!=null && issue.Length==0)
            {
                previewPng=SwfMemberPreview(e,normalized,token,out issue);
            }
            yield return new(path,name,e.Offset,e.Length,normalized,key){OriginalName=e.VirtualPath??e.Name,ArchiveIndex=i,XorKey=e.Method==Storage.Xor?e.Key:(byte)0,Regions=e.Regions,PreviewPng=previewPng,Issue=issue,
                UnityVirtualPath=e.VirtualPath,UnityPathSource=e.VirtualPathSource,UnityClassId=e.UnityClassId,UnityScript=e.UnityScript,
                ArchiveLayout=e.Method==Storage.UnityAudio?
                    "Unity AudioClip (83) · FSB5 · "+(reader.UnityBundle!=null?"UnityFS 逻辑偏移":e.Regions is {Count:>0}?
                        Path.GetRelativePath(reader.Root,e.Regions[0].Path):"SerializedFile 内联偏移"):null,
                X=e.Frame?.X??0,Y=e.Frame?.Y??0,W=e.Frame?.Width??0,H=e.Frame?.Height??0,
                FrameInfo=e.Frame==null?"":key,Role=e.Role,RequiredSourcePaths=reader.RequiredSourcePaths};
        }
    }

    private sealed record Fixed(long Table,int Count,int Width,int NameBytes,int PosAt,int SizeAt,
        long PayloadBase=0,long Minimum=0,byte Mask=0,Encoding? Text=null,Storage Codec=Storage.Plain);
    private static bool ReadTable(DirectoryReader r,string key)
    {
        Fixed? spec=key switch {
            "CRM"=>new(16,Count(r.Dword(8)),32,24,0,-1),
            "KPC"=>new(32,Count(r.Dword(8)),32,24,24,28,Mask:0x45),
            "DAT/yanepack"=>new(12,Count(r.Dword(8)),40,32,32,36),
            "ARC/SILKY'S"=>new(4,Count(r.Dword(0)),40,32,32,36),
            "DAT/VALKYRIA"=>Valkyria(r),
            "DAT/ANKH"=>new(4,Count(r.Dword(0)),20,12,16,12),
            "PCK/CIRCUS"=>Circus(r),
            "PAK/cromwell"=>new(20,Count(r.Dword(16)),20,12,12,16,Codec:Storage.Zlib),
            "SDA/MMFASS"=>new(8,Whole(r.Dword(4)-8L,28),28,20,20,24,PayloadBase:r.Dword(4)),
            "DAT/MIK01"=>new(r.Dword(10),Count(r.Word(8)),16,12,-1,12,Minimum:16),
            _=>null,
        };
        if(spec==null)return false;
        var f=spec;
        long end=f.Table+(long)f.Count*f.Width;
        Check(end<=r.Length && f.Table>=0);
        if(key=="KPC")Check(r.Dword(12)==f.Width*f.Count);
        long previousEnd=key=="DAT/MIK01"?16:end;
        for(int i=0;i<f.Count;i++)
        {
            long here=f.Table+i*f.Width;
            var row=r.Read(here,f.Width);
            if(f.Mask!=0)for(int j=0;j<row.Length;j++)row[j]^=f.Mask;
            int nameAt=key=="CRM"?8:0;
            string name=CString(row.AsSpan(nameAt,f.NameBytes),encoding:f.Text).Trim();
            long offset=f.PosAt<0?previousEnd:f.PayloadBase+U32(row.AsSpan(f.PosAt));
            long minimum=f.Minimum==0?end:f.Minimum;
            Check(offset>=minimum);
            if(key is "DAT/ANKH" or "DAT/yanepack" && i==0)Check(offset==end);
            long length;int expanded=0;
            if(f.Codec==Storage.Zlib || f.SizeAt<0)
            {
                long next=i+1==f.Count?r.Length:f.PayloadBase+r.Dword(here+f.Width+f.PosAt);
                length=next-offset;
                if(f.Codec==Storage.Zlib)expanded=checked((int)U32(row.AsSpan(f.SizeAt)));
            }
            else length=U32(row.AsSpan(f.SizeAt));
            if(key=="DAT/MIK01")Check(offset+length<=f.Table);
            if(key=="DAT/ANKH")name=r.Auto(name,offset,length);
            r.Add(name,offset,length,f.Codec,expanded);
            previousEnd=offset+length;
        }
        if (key=="DAT/VALKYRIA" && r.Rows.Count>0)Check(r.Rows[0].Offset==end);
        return true;
    }
    private static Fixed Valkyria(DirectoryReader r)
    {
        uint size=r.Dword(0);
        return new(4,Whole(size,268),268,260,260,264,PayloadBase:4+size);
    }
    private static Fixed Circus(DirectoryReader r)
    {
        int count=Count(r.Dword(0)), table=4+count*8;
        Check(r.Dword(4)==r.Dword(table+56));
        return new(table,count,64,56,56,60);
    }
}
