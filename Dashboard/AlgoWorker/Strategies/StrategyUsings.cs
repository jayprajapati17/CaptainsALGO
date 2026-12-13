// Every strategy lives in its own folder / namespace under AlgoWorker.Strategies. They all use the shared infrastructure
// (Configuration, Models, Services, Hubs, Persistence) and the shared EMA-trail building blocks, so those are imported once here.
global using AlgoWorker.Configuration;
global using AlgoWorker.Hubs;
global using AlgoWorker.Models;
global using AlgoWorker.Services;
global using AlgoWorker.Services.Persistence;
global using AlgoWorker.Services.Indicators;
global using AlgoWorker.Strategies.Dhruva;
global using AlgoWorker.Strategies.Prajna;
global using AlgoWorker.Strategies.Mahayog;
global using AlgoWorker.Strategies.Vajra;
global using AlgoWorker.Strategies.Sudarshan;
global using AlgoWorker.Strategies.Trinetra;
global using AlgoWorker.Strategies.Shatkon;
global using AlgoWorker.Strategies.Trishul;
global using AlgoWorker.Strategies.Shared;
global using AlgoWorker.Strategies.Shared.EmaTrail;
global using AlgoWorker.Strategies.Shared.FiveMin;
global using AlgoWorker.Strategies.Shared.Ema9x21;
global using AlgoWorker.Strategies;
global using AlgoWorker.Strategies.BankNifty;