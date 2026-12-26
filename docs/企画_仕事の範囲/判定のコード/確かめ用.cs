using DesktopCTL; using static DesktopCTL.ProhibitionJudge; using P=DesktopCTL.AdminPolicy.Prohibition;
int bad=0; void T(string n, Level a, Level e){ if(a!=e)bad++; Console.WriteLine($"{(a==e?"ok":"NG")} {n} {a}"); }
P Pl(string t, Level l, params string[] ex)=>new(){Kind=P.KindPlace,Target=t,Level=l,Except=ex.ToList()};
var a=new[]{Pl(@"D:\",Level.ReadOnly,@"D:\仕事\受注")};
T("drive", ForPlace(@"D:\x.txt",a),Level.ReadOnly); T("root",ForPlace(@"D:\",a),Level.ReadOnly);
T("except",ForPlace(@"D:\仕事\受注\a.xlsx",a),Level.None); T("sibling",ForPlace(@"D:\仕事\受注2\a.xlsx",a),Level.ReadOnly);
T("other",ForPlace(@"E:\a",a),Level.None); T("case",ForPlace(@"d:\仕事",a),Level.ReadOnly);
var b=new[]{Pl(@"D:\",Level.Forbid),Pl(@"D:\a",Level.ReadOnly)};
T("nest strong wins",ForPlace(@"D:\a\f",b),Level.Forbid);
var c=new[]{Pl(@"D:\",Level.Forbid),Pl(@"D:\a",Level.ReadOnly,@"D:\a\b")};
T("exc cancels outer",ForPlace(@"D:\a\b\f",c),Level.None);
var d=new[]{Pl(@"D:\",Level.ReadOnly,@"D:\a"),Pl(@"D:\a\b",Level.Forbid)};
T("ban in exc",ForPlace(@"D:\a\b\f",d),Level.Forbid); T("exc",ForPlace(@"D:\a\f",d),Level.None);
var e=new[]{Pl(@"D:\",Level.ReadOnly,@"D:\a"),Pl(@"D:\a",Level.Forbid)};
T("tie ban wins",ForPlace(@"D:\a\f",e),Level.Forbid);
var s=new[]{new P{Kind=P.KindOtherSites,Level=Level.Forbid,Except=new(){"example.co.jp"}},new P{Kind=P.KindSite,Target="game.example.co.jp",Level=Level.Forbid}};
T("site listed",ForSite("https://mail.example.co.jp/x",s),Level.None);T("site sub ban",ForSite("https://game.example.co.jp/",s),Level.Forbid);
T("others",ForSite("https://a.com/",s),Level.Forbid);T("lookalike",ForSite("https://badexample.co.jp/",s),Level.Forbid);T("file",ForSite("file:///C:/a.pdf",s),Level.None);
T("chrome",ForSite("chrome://newtab",s),Level.None);T("only ban",ForSite("https://a.com",s[1..]),Level.None);

{ var dr=new[]{@"D:\",@"H:\",@"C:\旧データ"}; var dk=@"C:\Users\A\Desktop"; var dc=new[]{@"C:\Users\A\Documents"};
 var au=new[]{@"D:\仕事\受注",@"D:\仕事\単価表",@"H:\VSCodium",@"D:\禁\中"};
 var ch=new Dictionary<string,Level>{[@"D:\仕事\単価表"]=Level.ReadOnly,[@"D:\禁"]=Level.Forbid,[@"D:\見"]=Level.ReadOnly,[@"D:\見\可"]=Level.None};
 void S(string n,RangeBuilder.Strength st,params (string p,Level e)[] xs){var r=RangeBuilder.Places(st,ch,au,dr,dk,dc); foreach(var x in xs) T(n+" "+x.p,ForPlace(x.p,r),x.e);}
 (string,Level)[] common={(@"D:\仕事\受注\a",Level.None),(@"D:\仕事\単価表\a",Level.ReadOnly),(@"H:\VSCodium\x.exe",Level.None),(@"D:\禁\中\a",Level.Forbid),(@"D:\見\a",Level.ReadOnly),(@"D:\見\可\a",Level.None)};
 S("なし",RangeBuilder.Strength.None,common); S("なし",RangeBuilder.Strength.None,(@"D:\x",Level.None),(dk+@"\a",Level.None));
 S("弱",RangeBuilder.Strength.Weak,common); S("弱",RangeBuilder.Strength.Weak,(@"D:\x",Level.ReadOnly),(dk+@"\a",Level.None));
 S("中",RangeBuilder.Strength.Medium,common); S("中",RangeBuilder.Strength.Medium,(@"D:\x",Level.Forbid),(@"C:\旧データ\a",Level.Forbid),(@"C:\Windows\a",Level.None),(dk+@"\a",Level.ReadOnly),(dc[0]+@"\a",Level.None));
 S("強",RangeBuilder.Strength.Strong,common); S("強",RangeBuilder.Strength.Strong,(@"H:\x",Level.Forbid),(dk+@"\a",Level.ReadOnly),(dc[0]+@"\a",Level.ReadOnly));
 var r3=RangeBuilder.Places(RangeBuilder.Strength.Strong,new Dictionary<string,Level>(),new[]{dc[0]+@"\受注"},dr,dk,dc); T("強でも受注",ForPlace(dc[0]+@"\受注\a",r3),Level.None);T("ほかの文書",ForPlace(dc[0]+@"\a",r3),Level.ReadOnly);
 var r2=RangeBuilder.Places(RangeBuilder.Strength.Strong,new Dictionary<string,Level>(),new[]{@"D:\",dk},dr,dk,dc);
 T("ドライブごと記録",ForPlace(@"D:\x",r2),Level.None);T("デスクトップが記録",ForPlace(dk+@"\a",r2),Level.None);T("ほかは強",ForPlace(dc[0]+@"\a",r2),Level.ReadOnly);}
Console.WriteLine($"bad={bad}");
namespace DesktopCTL { internal class AdminPolicy { public class Prohibition { public const string KindPlace="place",KindSite="site",KindOtherSites="otherSites",KindApp="app",KindUsb="usb"; public string Kind="",Target=""; public ProhibitionJudge.Level Level; public List<string> Except=new(); } } }
