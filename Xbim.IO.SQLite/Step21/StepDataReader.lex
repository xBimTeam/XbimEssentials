%using Xbim.IO.Parser;
%namespace Xbim.IO.SQLite

%option verbose, summary, noCompressNext, noPersistBuffer, noParser

%{
%}

%%

%{
		
%}
"\t"																{ }
" "																	{ }
[\n]																{ } 
[\r]																{ } 
[\0]+																{ } 
#[0-9]+															    { SetObjectValue( yylabel );} 
[\-\+0-9][0-9]*													    { SetIntegerValue( yytext ); } 
[\-\+\.0-9][\.0-9]+												    { SetFloatValue( yytext ); } 
[\-\+\.0-9][\.0-9]+E[\-\+0-9][0-9]*								    { SetFloatValue( yytext ); } 
[\']([\n]|[\040-\046\050-\176]|[\'][\']|[^\\][^X][^0](\\\'))*[\']   { SetStringValue( yytext ); } 
[\"][0-9A-F]+[\"] 													{ SetHexValue( yytext ); } 
[\.][TF][\.]														{ SetBooleanValue( yytext ); } 
[\.][U][\.]															{ } 
[\.][A-Z0-9_]+[\.]													{ SetEnumValue( yytext ); } 
[$]																	{ } 
[(]		{ BeginList(); }
[)]		{ EndList(); }
[,]		{ NextParameter(); }
[\*]	{ }
[;]		{ EndEntity(); return 0; }

[a-zA-Z0-9_]+	{ BeginNestedType( yytext ); }

%%

