call CrossBible.Msix\make.bat clean
call CrossBible.Msi\make.bat
call CrossBible.LinuxPackages\make.bat
call CrossBible.Android\make.bat

rem The fonts of the app (CrossBible.Library\Assets) in one zip, for the release: crossbible-fonts.zip, no version in the name (the release job of GitHub makes the same file).
if not exist publish mkdir publish
if exist publish\crossbible-fonts.zip del publish\crossbible-fonts.zip
powershell -NoProfile -Command "Compress-Archive -Path (Get-ChildItem 'CrossBible.Library\Assets\*' -Include *.ttf,*.otf,*.ttc).FullName -DestinationPath 'publish\crossbible-fonts.zip'"
