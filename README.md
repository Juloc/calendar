<p align="center"><img src="docs/pictures/head.webp" alt="Calendar: your day, with room for the things you want to do"></p>

<p align="center">
  <a href="https://github.com/Juloc/calendar/releases"><img src="https://img.shields.io/github/v/release/Juloc/calendar?include_prereleases&display_name=release&label=release&color=0a66ff" alt="Newest release"></a>
  <img src="https://img.shields.io/badge/.NET-10-512bd4?logo=dotnet&logoColor=white" alt=".NET 10">
  <img src="https://img.shields.io/badge/PostgreSQL-18-4169e1?logo=postgresql&logoColor=white" alt="PostgreSQL 18">
  <img src="https://img.shields.io/badge/Docker-ready-2496ed?logo=docker&logoColor=white" alt="Runs in Docker">
  <a href="https://github.com/Juloc/JulOS"><img src="https://img.shields.io/badge/part_of-JulOS-8b6fe0" alt="Part of JulOS"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/licence-MIT-2ea44f" alt="MIT licence"></a>
</p>

<p align="center">
  <a href="#install-it">Install</a> ·
  <a href="https://github.com/Juloc/calendar/releases">What is new</a> ·
  <a href="https://github.com/Juloc/JulOS">JulOS</a> ·
  <a href="https://github.com/Juloc/calendar/issues">Something is wrong?</a>
</p>

## It plans the day around your appointments

A walk, training three times a week, a real lunch break: Calendar finds the gaps and puts them in.

![A week with appointments in blue and the planned routines in green](docs/pictures/week.webp)

## Your Google calendar stays as it is

Calendar reads it and writes its plan into a calendar of its own. Delete that one, and nothing else is gone.

<img src="docs/pictures/day-phone.webp" width="49%" alt="A day on a phone"> <img src="docs/pictures/month-phone-dark.webp" width="49%" alt="A month on a phone in the dark">

## Bins, holidays and birthdays are in there too

Add your bin and holiday calendar once, and your birthdays. You never have to type them again.

![A month with bins, holidays and birthdays](docs/pictures/month.webp)

## Just type it

"Dentist Friday 3 pm" is enough.

![A typed line that became an appointment on Friday at 15:00](docs/pictures/quick.webp)

## At home in JulOS

<a href="https://github.com/Juloc/JulOS"><img src="docs/pictures/julos.webp" alt="Part of JulOS: your own desk in the browser, one sign-in for all your apps"></a>

Calendar opens in a window on your JulOS desk, next to your mail, your files and everything else. You sign in once. It also runs fine on its own.

## Install it

Open the store in [JulOS](https://github.com/Juloc/JulOS), choose Calendar and press Install.

Without JulOS, all you need is Docker and one file:

```bash
curl -O https://raw.githubusercontent.com/Juloc/calendar/main/docker-compose.yml
docker compose up -d
docker compose logs app
```

Open `http://localhost:8080` and type in the setup code from the last command.

To update, run `docker compose pull` and then `docker compose up -d` again.

Google, a reverse proxy and backups: [docs/INSTALL.md](docs/INSTALL.md).
