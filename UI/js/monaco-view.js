(()=>{
'use strict';
const $=id=>document.getElementById(id);
let editor, model, font=13, wrap=false, mini=true, lastText, lastLang;
window.MonacoEnvironment={getWorkerUrl:()=> 'https://studio.invalid/monaco/vs/base/worker/workerMain.js'};
window.studioEditor={show(text,lang){if(!editor)return false;const language=lang==='IL'?'cil':'csharp';if(lastText!==text||lastLang!==language){model.setValue(text);monaco.editor.setModelLanguage(model,language);editor.setPosition({lineNumber:1,column:1});editor.setScrollTop(0);lastText=text;lastLang=language;}return true;},revealLine(line){if(!editor||line<1||line>model.getLineCount())return false;editor.setSelection({startLineNumber:line,startColumn:1,endLineNumber:line,endColumn:model.getLineMaxColumn(line)});editor.revealLineInCenter(line);return true;},find(q){if(!editor)return false;editor.getAction('actions.find').run();const controller=editor.getContribution('editor.contrib.findController');if(controller?.getState)controller.getState().change({searchString:q},true);return true;}};
if(typeof require!=='function')return;
require.config({paths:{vs:'monaco/vs'}});
require(['vs/editor/editor.main'],()=>{
monaco.languages.register({id:'cil'});
monaco.languages.setMonarchTokensProvider('cil',{tokenizer:{root:[[/\/\/.*$/,'comment'],[/"(?:[^"\\]|\\.)*"/,'string'],[/\bIL_[0-9a-fA-F]+\b/,'label'],[/\.[a-zA-Z][\w.]*/,'keyword'],[/\b(?:ld\w*|st\w*|br\w*|call\w*|ret|nop|pop|dup|newobj|throw|leave\w*|switch|add|sub|mul|div|conv\w*|instance|cil|managed|void|class|valuetype|private|public|static)\b/,'keyword'],[/\b(?:0x[\da-fA-F]+|\d+)\b/,'number']]}});
monaco.languages.setLanguageConfiguration('cil',{comments:{lineComment:'//'},brackets:[['{','}'],['[',']'],['(',')']]});
monaco.editor.defineTheme('eclipse-graphite',{base:'vs-dark',inherit:true,rules:[{token:'keyword',foreground:'82AAFF'},{token:'string',foreground:'CEAD8C'},{token:'comment',foreground:'929299'},{token:'label',foreground:'89C8A6'}],colors:{'editor.background':'#111112','editor.foreground':'#E0E0E3','editorLineNumber.foreground':'#77777D','editor.lineHighlightBackground':'#242426','editor.selectionBackground':'#343B47','editorWidget.background':'#242426','editorWidget.border':'#37373A','minimap.background':'#19191B'}});
model=monaco.editor.createModel('','csharp');
$('monaco-view').hidden=false;
editor=monaco.editor.create($('monaco-view'),{model,theme:'eclipse-graphite',readOnly:true,domReadOnly:true,automaticLayout:true,fontFamily:'Consolas, monospace',fontSize:font,minimap:{enabled:true},wordWrap:'off',folding:true,scrollBeyondLastLine:false,links:false,hover:{enabled:false},quickSuggestions:false,contextmenu:true,unicodeHighlight:{ambiguousCharacters:true,invisibleCharacters:true}});
$('code-view').hidden=true;
$('editor-find').onclick=()=>editor.getAction('actions.find').run();
$('editor-wrap').onclick=()=>{wrap=!wrap;editor.updateOptions({wordWrap:wrap?'on':'off'});$('editor-wrap').setAttribute('aria-pressed',String(wrap));};
$('editor-mini').onclick=()=>{mini=!mini;editor.updateOptions({minimap:{enabled:mini}});$('editor-mini').setAttribute('aria-pressed',String(mini));};
for(const [id,delta] of [['editor-minus',-1],['editor-plus',1]])$(id).onclick=()=>{font=Math.max(9,Math.min(28,font+delta));editor.updateOptions({fontSize:font});};
editor.onDidChangeCursorPosition(e=>{$('editor-position').textContent=`Ln ${e.position.lineNumber}, Col ${e.position.column} · Read-only`;});
if(typeof renderCode==='function')renderCode();
},err=>{console.error('Monaco initialization failed',err);$('editor-position').textContent='Monaco unavailable · Basic viewer';});
})();
