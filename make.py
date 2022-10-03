import argparse
import json
import multiprocessing as mp
from multiprocessing import get_context
import os
import subprocess as sp
import time

try:
    from tqdm import tqdm
except ImportError as e:
    print("Can't find 'tqdm' package. Try `pip3 install tqdm`.")
    quit()

REPO = "gcr.io"
GCP_PROJ = "winged-memory-274312"
TAG_VERSION = "dev_latest"


class bcolours:
    HEADER = '\033[95m'
    OKBLUE = '\033[94m'
    OKCYAN = '\033[96m'
    OKGREEN = '\033[92m'
    WARNING = '\033[93m'
    GRAY = '\033[98m'
    FAIL = '\033[91m'
    ENDC = '\033[0m'
    BOLD = '\033[1m'
    UNDERLINE = '\033[4m'


with open('build_artifacts.json') as json_file:
    projects = json.load(json_file)


def dockerstep(project, stage):
    cmd = ["docker", "build"]
    if("UseArm64" in project[1].keys() and project[1]["UseArm64"]):
        cmd.extend([ "--platform", "linux/amd64"])
    cmd.extend(["--target", stage, "-t", f"{REPO}/{GCP_PROJ}/{project[0]}:{TAG_VERSION}", "-f", f"{project[1]['Dockerfile']}", "."])
           
    retcode = sp.call(cmd, stdout=open(
        f"buildLogs/{project[0]}/{project[0]}-{stage}.log", 'w'), stderr=sp.STDOUT)
    return (retcode, {'docker': True})


def build(project):
    if not args.dockerbuild and "LocalBuildOptions" in project[1].keys() and "Build" in project[1]["LocalBuildOptions"].keys():
        buildcmds = []
        if "SDK" in project[1]["LocalBuildOptions"].keys() and project[1]["LocalBuildOptions"]["SDK"] == "java":
            buildcmds = ["mvn", "-DskipTests", "-f", f"{project[1]['LocalBuildOptions']['Build']}/pom.xml", "package"]
        else:
            buildcmds = ["dotnet", "publish", f"{project[1]['LocalBuildOptions']['Build']}/.", "-c", "Release"]
        retcode = sp.call(buildcmds, stdout=open(
            f"buildLogs/{project[0]}/{project[0]}-build.log", 'w'), stderr=sp.STDOUT)
        return (retcode, {'docker': False})
    else:
        return dockerstep(project, "Build")


def test(project):
    if not args.dockerbuild and "LocalBuildOptions" in project[1].keys() and "Test" in project[1]["LocalBuildOptions"].keys():
        buildcmds = []
        if "SDK" in project[1]["LocalBuildOptions"].keys() and project[1]["LocalBuildOptions"]["SDK"] == "java":
            buildcmds = ["mvn", "-f", f"{project[1]['LocalBuildOptions']['Test']}/pom.xml", "test"]
        else:
            buildcmds = ["dotnet", "test", f"{project[1]['LocalBuildOptions']['Build']}/."]
        retcode = sp.call(buildcmds, stdout=open(f"buildLogs/{project[0]}/{project[0]}-Test.log", 'w'), stderr=sp.STDOUT)
        return (retcode, {'docker': False})
    else:
        return dockerstep(project, "Test")

def image(project):
    if "Dockerfile" in project[1].keys():
        return dockerstep(project, "Runtime")

def tag(project):
    for tag in project[1]['Tags']:
        retcode = sp.call(["docker", "tag", f"{REPO}/{GCP_PROJ}/{project[0]}:dev_latest", f"{REPO}/{GCP_PROJ}/{project[0]}:{tag}"],
                          stdout=open(f"buildLogs/{project[0]}/{project[0]}-tag.log", 'w'), stderr=sp.STDOUT)
        if retcode != 0:
            return (retcode, {})
    return (retcode, {})

def push(project):
    for tag in project[1]['Push']:
        retcode = sp.call(["docker", "push", f"{REPO}/{GCP_PROJ}/{project[0]}:{tag}"], stdout=open(
            f"buildLogs/{project[0]}/{project[0]}-push.log", 'w'), stderr=sp.STDOUT)
        if retcode != 0:
            return (retcode, {})
    return (retcode, {})


def cleanup():
    tqdm.write("\n")
    cmds = [
        ("Cleaning dangling images:", "docker image prune -f | tail -n 1")
    ]
    for action, cmd in cmds:
        tqdm.write(action)
        ps = sp.Popen(cmd, shell=True, stdout=sp.PIPE, stderr=sp.STDOUT)
        output = ps.communicate()[0]
        tqdm.write(output.decode())


def dockerUp():
    tqdm.write("\nStarting Docker Compose")
    p = sp.Popen(["docker-compose", "-f", "docker-compose.yml", "up"]).wait()


def dockerRemoteUp():
    tqdm.write("\nStarting Docker Compose Remote")
    p = sp.Popen(
        ["docker-compose", "-f", "docker-compose-remote.yml", "up"]).wait()


parser = argparse.ArgumentParser()
# What to make
parser.add_argument("-b", "--build", help="Build", action='store_true')
parser.add_argument("-t", "--test", help="Test", action='store_true')
parser.add_argument("-i", "--image", help="Create Docker Image", action='store_true')
# How to make it
parser.add_argument("--dockerbuild", help="Prefer running build steps within docker rather than installed SDKs", action='store_true')
parser.add_argument("-m", "--multi", help="Multiprocess build", action='store_true')
# What to specifically include/exclude
parser.add_argument('-s', "--services",help="Specific services to make", action='append', nargs='+')
parser.add_argument('-es', "--exclude",help="Excludes specific services to make", action='append', nargs='+')
# Post-make steps
parser.add_argument("--tags", help="Create Additional Docker Tag", action='append', nargs='+')
parser.add_argument('-p', "--push", help="Tags to push", action='append', nargs='+')
parser.add_argument('-d', "--docker", help="Start Docker Compose after run", action='store_true')
parser.add_argument('-dr', "--dockerremote",help="Start Docker Compose after run with Remote Database", action='store_true')
parser.add_argument("-nc", "--nocleanup", help="Prevents dangling image cleanup after running the build", action='store_true')

args = parser.parse_args()

steps = {}
if args.build:
    steps['Build'] = build
if args.test:
    steps['Test'] = test
if args.image or args.tags:
    steps['Image'] = image
if args.tags:
    steps['Tags'] = tag
    for project in projects:
        project[1]['Tags'] = [
            item for sublist in args.tags for item in sublist]
if args.push:
    steps['Push'] = push
    for project in projects:
        project[1]['Push'] = [
            item for sublist in args.push for item in sublist]
if args.services:
    services = [item for sublist in args.services for item in sublist]
    projects = [proj for proj in projects if proj[0] in services]

if args.exclude:
    services = [item for sublist in args.exclude for item in sublist]
    for item in services:
        for project in projects:
            if item in project:
                projects.remove(project)


def headers():
    headers = f'\n{bcolours.UNDERLINE}{"Project":<20}'
    for step in steps:
        headers += f'{step:<20}'
    headers += f'{bcolours.ENDC}'
    tqdm.write(headers)


def work(project):
    results = {i: '- skipped' for i in steps}
    colours = {i: f'{bcolours.WARNING}' for i in steps}
    lastStepFailed = False
    for step, stepFunction in steps.items():
        if lastStepFailed:
            break
        if step in project[1].keys() and project[1][step]:
            retcode, res = stepFunction(project)

            if retcode == 0:
                if('docker' in res.keys()):
                    if(res['docker']):
                        results[step] = u'\u2713 docker'
                        colours[step] = f'{bcolours.OKGREEN}'
                    else:
                        results[step] = u'\u2713 local sdk'
                        colours[step] = f'{bcolours.OKCYAN}'
                else:
                    results[step] = u'\u2713'
                    colours[step] = f'{bcolours.OKGREEN}'
            elif retcode == 2:
                passed = res['Passed']
                total = res['Total']
                results[step] = f'{passed}/{total}'
                colours[step] = f'{bcolours.WARNING}' if passed != 0 else f'{bcolours.FAIL}'
            else:
                if(res['docker']):
                    results[step] = 'x fail docker'
                    colours[step] = f'{bcolours.FAIL}'
                else:
                    results[step] = 'x fail local sdk'
                    colours[step] = f'{bcolours.FAIL}'
                lastStepFailed = True
        else:
            results[step] = '-'
            colours[step] = f'{bcolours.GRAY}'
        if not args.multi:
            pbar.update(1)

    print_result(project[0], results.values(), colours.values())
    return 0


def print_result(project, results, colours):
    msg = f'{project:<20}'
    for result, colour in zip(results, colours):
        msg += f'{colour}{result:<20}{bcolours.ENDC}'
    tqdm.write(msg)


if __name__ == '__main__':
    # ensure folders exist for logging
    sp.call(["mkdir", "buildLogs"], stdout=open(
        os.devnull, 'w'), stderr=sp.STDOUT)
    for project in projects:
        sp.call(["mkdir", f"buildLogs/{project[0]}"],
                stdout=open(os.devnull, 'w'), stderr=sp.STDOUT)
    # print(str(count) + " procs available")

    headers()

    # Set up the parallel task pool to use all available processors

    if args.multi:
        with get_context("spawn").Pool() as pool:
            pool.map(work, projects)
    else:
        with tqdm(total=len(steps) * len(projects)) as pbar:
            # pool.map(work, projects)
            for project in projects:
                work(project)

    if not args.nocleanup:
        cleanup()

    if args.docker:
        dockerUp()
    elif args.dockerremote:
        dockerRemoteUp()
