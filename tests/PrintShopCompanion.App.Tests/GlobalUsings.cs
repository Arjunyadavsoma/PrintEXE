// Global usings for the App.Tests project (the Infrastructure.Tests pattern):
// UseWPF=true changes the implicit usings and drops System.IO/HttpClient
// from the default set, so pin them here for every test file.

global using System.IO;
global using System.Net.Http;
