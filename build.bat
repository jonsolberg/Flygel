@echo off
rem Builds Flygel.exe into the publish folder (needs the .NET 10 SDK).
dotnet publish Flygel\Flygel.csproj -c Release -o publish
